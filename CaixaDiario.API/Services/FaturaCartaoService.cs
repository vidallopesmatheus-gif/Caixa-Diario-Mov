using System.Text.Json;
using CaixaDiario.API.Data;
using CaixaDiario.API.DTOs.FaturasCartao;
using CaixaDiario.API.Enums;
using CaixaDiario.API.Exceptions;
using CaixaDiario.API.Models;
using CaixaDiario.API.Repositories.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace CaixaDiario.API.Services;

/// <summary>
/// Fatura de cartão não é uma entidade própria no banco — é calculada na hora, agrupando as
/// compras (Saidas) da conta CartaoCredito pela competência em que caem (ver ObterCompetencia,
/// que usa ContaBancaria.DiaFechamento). O pagamento, esse sim, é persistido (PagamentoFatura),
/// porque precisa sobreviver a reclassificação/estorno e alimentar o saldo devedor.
///
/// v1 não reconhece juros/multa quando o valor pago é menor que o total da fatura — a diferença
/// simplesmente continua como saldo devedor, rolando pra próxima competência sem gerar despesa
/// nova (decisão registrada no PR que introduziu cartão de crédito).
/// </summary>
public class FaturaCartaoService : IFaturaCartaoService
{
    private const decimal ToleranciaQuitacao = 0.005m;

    private readonly IContaBancariaRepository _contaRepo;
    private readonly IRegistroRepository _registroRepo;
    private readonly IPagamentoFaturaRepository _pagamentoRepo;
    private readonly ICategoriaRepository _categoriaRepo;
    private readonly IAuditService _auditService;
    private readonly AppDbContext _context;
    private readonly IFaturaRepository _faturaRepo;
    private readonly ITransferenciaRepository _transferenciaRepo;
    private readonly IParcelamentoDeteccaoService _parcelamentoDeteccaoService;
    private readonly IParcelamentoRepository _parcelamentoRepo;
    private readonly TimeProvider _timeProvider;

    public FaturaCartaoService(
        IContaBancariaRepository contaRepo,
        IRegistroRepository registroRepo,
        IPagamentoFaturaRepository pagamentoRepo,
        ICategoriaRepository categoriaRepo,
        IAuditService auditService,
        AppDbContext context,
        IFaturaRepository faturaRepo,
        ITransferenciaRepository transferenciaRepo,
        IParcelamentoDeteccaoService parcelamentoDeteccaoService,
        IParcelamentoRepository parcelamentoRepo,
        TimeProvider? timeProvider = null)
    {
        _contaRepo = contaRepo;
        _registroRepo = registroRepo;
        _pagamentoRepo = pagamentoRepo;
        _categoriaRepo = categoriaRepo;
        _auditService = auditService;
        _context = context;
        _faturaRepo = faturaRepo;
        _transferenciaRepo = transferenciaRepo;
        _parcelamentoDeteccaoService = parcelamentoDeteccaoService;
        _parcelamentoRepo = parcelamentoRepo;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<List<string>> ListarBancosAsync(Guid contaCartaoId, Guid usuarioLogadoId, string perfil)
    {
        var conta = await ObterCartaoOuFalharAsync(contaCartaoId);
        VerificarAcesso(conta.ClienteId, usuarioLogadoId, perfil);
        return await _faturaRepo.ListarBancosDistintosPorClienteAsync(conta.ClienteId);
    }

    public async Task<List<FaturaCartaoDto>> ListarFaturasAsync(Guid contaCartaoId, Guid usuarioLogadoId, string perfil)
    {
        var conta = await ObterCartaoOuFalharAsync(contaCartaoId);
        VerificarAcesso(conta.ClienteId, usuarioLogadoId, perfil);
        return await ListarFaturasInternoAsync(conta);
    }

    public async Task<FaturaCartaoDto?> SugerirFaturaAsync(
        Guid contaCartaoId, decimal valor, DateOnly data, Guid usuarioLogadoId, string perfil)
    {
        var conta = await ObterCartaoOuFalharAsync(contaCartaoId);
        VerificarAcesso(conta.ClienteId, usuarioLogadoId, perfil);

        var faturas = (await ListarFaturasInternoAsync(conta)).Where(f => f.Status != "Paga").ToList();
        if (faturas.Count == 0) return null;
        if (EscolherFaturaDoPagamento(faturas, data, valor, null) is { } pelaRegra) return pelaRegra;

        // Confirmação de qual fatura é sempre do usuário — isto só pré-seleciona a opção mais
        // provável. Prioriza valor batendo exatamente (duas faturas de bancos diferentes raramente
        // têm o mesmo saldo devedor, então valor exato já costuma apontar o banco certo também);
        // sem match exato, cai pro "mais parecido" como fallback. Desempate por vencimento mais
        // próximo da data do pagamento.
        var exatas = faturas.Where(f => Math.Abs(f.SaldoDevedor - valor) <= ToleranciaQuitacao).ToList();
        var candidatas = exatas.Count > 0 ? exatas : faturas;

        return candidatas
            .OrderBy(f => Math.Abs(f.SaldoDevedor - valor))
            .ThenBy(f => Math.Abs(f.DataVencimento.DayNumber - data.DayNumber))
            .First();
    }

    public async Task<PagamentoFaturaDto> VincularPagamentoAsync(
        VincularPagamentoFaturaDto dto, Guid usuarioLogadoId, string perfil)
    {
        var contaOrigem = await _contaRepo.ObterPorIdAsync(dto.ContaOrigemId)
            ?? throw new ApiException(404, CodigoRetorno.REGISTRO_NAO_ENCONTRADO, "Conta bancária não encontrada.");
        VerificarAcesso(contaOrigem.ClienteId, usuarioLogadoId, perfil);

        var contaCartao = await ObterCartaoOuFalharAsync(dto.ContaCartaoId);
        if (contaCartao.ClienteId != contaOrigem.ClienteId)
            throw new ApiException(403, CodigoRetorno.ACESSO_NEGADO, "Acesso negado.");
        if (!contaCartao.Ativa)
            throw new ApiException(400, CodigoRetorno.CONTA_INATIVA, "O cartão deve estar ativo.");

        var registro = await _registroRepo.ObterPorContaEDataAsync(dto.ContaOrigemId, dto.Data)
            ?? throw new ApiException(404, CodigoRetorno.REGISTRO_NAO_ENCONTRADO, "Lançamento não encontrado.");
        var item = registro.Saidas.FirstOrDefault(s => s.Id == dto.LancamentoId)
            ?? throw new ApiException(404, CodigoRetorno.REGISTRO_NAO_ENCONTRADO, "Lançamento não encontrado.");
        if (item.TransferenciaId.HasValue || item.PagamentoFaturaId.HasValue)
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Este lançamento já foi classificado.");

        var pagamentoId = Guid.NewGuid();
        var valorPago = item.Valor;

        // Transacional pelo mesmo motivo de ConverterLancamentoAsync: a ponta original, a
        // contrapartida no cartão e o registro de PagamentoFatura têm que ser gravados juntos —
        // sem isso, um retry sem essas marcas duplicaria o abatimento na dívida do cartão.
        await using var transacao = _context.Database.IsRelational()
            ? await _context.Database.BeginTransactionAsync()
            : null;

        item.TipoCusto = LancamentoFiltro.TipoPagamentoFatura;
        item.Categoria = "Pagamento de fatura";
        item.PagamentoFaturaId = pagamentoId;
        item.PendenteCategorizacao = false;
        registro.Saidas = new List<ItemFinanceiroSaida>(registro.Saidas); // força o EF a detectar a mudança (jsonb)
        registro.SalvoEm = DateTime.UtcNow;
        await _registroRepo.AtualizarAsync(registro);

        var (regCartao, novo) = await RegistroDiaHelper.ResolverOuCriarAsync(_registroRepo, contaCartao, dto.Data);
        regCartao.Entradas = new List<ItemFinanceiro>(regCartao.Entradas)
        {
            new()
            {
                Id = Guid.NewGuid(),
                Descricao = $"Pagamento fatura {dto.Competencia}",
                Valor = valorPago,
                Categoria = "Pagamento de fatura",
                TipoCusto = LancamentoFiltro.TipoPagamentoFatura,
                PagamentoFaturaId = pagamentoId,
            },
        };
        // Saldo do cartão é negativo (dívida) — somar o valor pago reduz a dívida em direção a zero.
        regCartao.SaldoFinal += valorPago;
        regCartao.SalvoEm = DateTime.UtcNow;
        await RegistroDiaHelper.PersistirAsync(_registroRepo, regCartao, novo);
        // Bug real em produção (saldo não fecha com o extrato): esta entrada no cartão é sempre NOVA
        // (nunca existia antes), igual à contrapartida de transferência — precisa de cascata.
        await RegistroService.RecalcularContaInteiraAsync(_registroRepo, contaCartao.Id, contaCartao.SaldoInicial);

        var pagamento = new PagamentoFatura
        {
            Id = pagamentoId,
            ClienteId = contaOrigem.ClienteId,
            ContaCartaoId = dto.ContaCartaoId,
            ContaOrigemId = dto.ContaOrigemId,
            Competencia = dto.Competencia,
            FaturaId = dto.FaturaId,
            ValorPago = valorPago,
            Data = dto.Data,
            CriadoEm = DateTime.UtcNow,
        };
        var criado = await _pagamentoRepo.AdicionarAsync(pagamento);
        if (transacao != null) await transacao.CommitAsync();

        var resultado = MapToDto(criado, contaCartao.Nome, contaOrigem.Nome);

        await _auditService.LogAsync(contaOrigem.ClienteId, usuarioLogadoId, "PagamentoFatura", "Vincular",
            pagamentoId.ToString(), null, JsonSerializer.Serialize(resultado));

        return resultado;
    }

    // Item F4 do bundle D6JWEAJa: paga uma fatura direto da tela de Faturas — diferente de
    // VincularPagamentoAsync, não precisa de um lançamento já existente pra reclassificar; cria a
    // saída na conta de origem e a entrada no cartão do zero (mesma ideia de TransferenciaService.
    // CriarAsync pra transferências "do zero"). Por ser dinheiro novo saindo da origem (não uma
    // reclassificação de algo que já tinha efeito no saldo), cascata o saldo da origem — diferente
    // de VincularPagamentoAsync, que não cascata porque o lançamento já existia antes.
    public async Task<PagamentoFaturaDto> PagarFaturaAsync(
        Guid contaCartaoId, PagarFaturaDto dto, Guid usuarioLogadoId, string perfil)
    {
        var contaCartao = await ObterCartaoOuFalharAsync(contaCartaoId);
        VerificarAcesso(contaCartao.ClienteId, usuarioLogadoId, perfil);
        if (!contaCartao.Ativa)
            throw new ApiException(400, CodigoRetorno.CONTA_INATIVA, "O cartão deve estar ativo.");

        // Money Vision ("Pagar fatura criou entrada sem saída"): sem conta de origem não há pagamento.
        var contaOrigem = dto.ContaOrigemId == Guid.Empty ? null : await _contaRepo.ObterPorIdAsync(dto.ContaOrigemId);
        if (contaOrigem == null || contaOrigem.ClienteId != contaCartao.ClienteId)
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS,
                "Escolha a conta de onde saiu o pagamento.", "contaOrigemId");
        if (contaOrigem.Tipo == "CartaoCredito")
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS,
                "Escolha uma conta que não seja de cartão para pagar a fatura.", "contaOrigemId");
        if (!contaOrigem.Ativa)
            throw new ApiException(400, CodigoRetorno.CONTA_INATIVA, "A conta de origem deve estar ativa.");

        var fatura = EncontrarFatura(await ListarFaturasInternoAsync(contaCartao), dto.FaturaId, dto.Competencia);
        if (fatura.Status == "Paga")
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Esta fatura já está paga.");

        var valorPago = dto.Valor ?? fatura.SaldoDevedor;
        if (valorPago <= 0)
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Informe um valor maior que zero.", "valor");

        var pagamentoId = Guid.NewGuid();

        await using var transacao = _context.Database.IsRelational()
            ? await _context.Database.BeginTransactionAsync()
            : null;

        var (regOrigem, novoOrigem) = await RegistroDiaHelper.ResolverOuCriarAsync(_registroRepo, contaOrigem, dto.Data);
        regOrigem.Saidas = new List<ItemFinanceiroSaida>(regOrigem.Saidas)
        {
            new()
            {
                Id = Guid.NewGuid(), Descricao = $"Pagamento fatura {dto.Competencia} — {contaCartao.Nome}",
                Valor = valorPago, Categoria = "Pagamento de fatura", TipoCusto = LancamentoFiltro.TipoPagamentoFatura,
                PagamentoFaturaId = pagamentoId,
            },
        };
        regOrigem.SaldoFinal -= valorPago;
        regOrigem.SalvoEm = DateTime.UtcNow;
        await RegistroDiaHelper.PersistirAsync(_registroRepo, regOrigem, novoOrigem);

        var registrosDaOrigem = await _registroRepo.ListarPorContaAsync(contaOrigem.Id);
        await RegistroService.RecalcularDiasSeguintesAsync(_registroRepo, contaOrigem.Id, dto.Data, regOrigem.SaldoFinal, registrosDaOrigem);

        var (regCartao, novoCartao) = await RegistroDiaHelper.ResolverOuCriarAsync(_registroRepo, contaCartao, dto.Data);
        regCartao.Entradas = new List<ItemFinanceiro>(regCartao.Entradas)
        {
            new()
            {
                Id = Guid.NewGuid(), Descricao = $"Pagamento fatura {dto.Competencia}", Valor = valorPago,
                Categoria = "Pagamento de fatura", TipoCusto = LancamentoFiltro.TipoPagamentoFatura,
                PagamentoFaturaId = pagamentoId,
            },
        };
        // Saldo do cartão é negativo (dívida) — somar o valor pago reduz a dívida em direção a zero.
        regCartao.SaldoFinal += valorPago;
        regCartao.SalvoEm = DateTime.UtcNow;
        await RegistroDiaHelper.PersistirAsync(_registroRepo, regCartao, novoCartao);
        // Ver comentário equivalente em VincularPagamentoAsync — a entrada no cartão é sempre nova.
        await RegistroService.RecalcularContaInteiraAsync(_registroRepo, contaCartao.Id, contaCartao.SaldoInicial);

        var pagamento = new PagamentoFatura
        {
            Id = pagamentoId, ClienteId = contaOrigem.ClienteId, ContaCartaoId = contaCartaoId,
            ContaOrigemId = dto.ContaOrigemId, Competencia = dto.Competencia, FaturaId = fatura.Id,
            ValorPago = valorPago, Data = dto.Data, CriadoEm = DateTime.UtcNow,
        };
        var criado = await _pagamentoRepo.AdicionarAsync(pagamento);
        if (transacao != null) await transacao.CommitAsync();

        var resultado = MapToDto(criado, contaCartao.Nome, contaOrigem.Nome);

        await _auditService.LogAsync(contaOrigem.ClienteId, usuarioLogadoId, "PagamentoFatura", "Pagar",
            pagamentoId.ToString(), null, JsonSerializer.Serialize(resultado));

        return resultado;
    }

    public async Task DesvincularPagamentoAsync(Guid id, Guid usuarioLogadoId, string perfil)
    {
        var pagamento = await _pagamentoRepo.ObterPorIdAsync(id)
            ?? throw new ApiException(404, CodigoRetorno.PAGAMENTO_FATURA_NAO_ENCONTRADO, "Pagamento não encontrado.");
        VerificarAcesso(pagamento.ClienteId, usuarioLogadoId, perfil);

        await using var transacao = _context.Database.IsRelational()
            ? await _context.Database.BeginTransactionAsync()
            : null;

        var regOrigem = await _registroRepo.ObterPorContaEDataAsync(pagamento.ContaOrigemId, pagamento.Data);
        var itemOrigem = regOrigem?.Saidas.FirstOrDefault(s => s.PagamentoFaturaId == pagamento.Id);
        if (regOrigem != null && itemOrigem != null)
        {
            itemOrigem.Categoria = string.Empty;
            itemOrigem.TipoCusto = null;
            itemOrigem.PagamentoFaturaId = null;
            itemOrigem.PendenteCategorizacao = true;
            regOrigem.Saidas = new List<ItemFinanceiroSaida>(regOrigem.Saidas);
            regOrigem.SalvoEm = DateTime.UtcNow;
            await _registroRepo.AtualizarAsync(regOrigem);
        }

        // Diferente da contrapartida de transferência (que pode ter sido vinculada a um lançamento
        // já real do extrato), a entrada no cartão só existe porque este pagamento foi vinculado —
        // não é uma transação independente. Por isso ela é removida, não só desmarcada.
        var regCartao = await _registroRepo.ObterPorContaEDataAsync(pagamento.ContaCartaoId, pagamento.Data);
        var itemCartao = regCartao?.Entradas.FirstOrDefault(e => e.PagamentoFaturaId == pagamento.Id);
        if (regCartao != null && itemCartao != null && itemCartao.TransferenciaId.HasValue)
        {
            // Transferência vinculada à fatura: o dinheiro chegou de verdade — só deixa de abater a fatura.
            itemCartao.PagamentoFaturaId = null;
            regCartao.Entradas = new List<ItemFinanceiro>(regCartao.Entradas);
            regCartao.SalvoEm = DateTime.UtcNow;
            await _registroRepo.AtualizarAsync(regCartao);
        }
        else if (regCartao != null && itemCartao != null)
        {
            regCartao.Entradas = regCartao.Entradas.Where(e => e.Id != itemCartao.Id).ToList();
            regCartao.SaldoFinal -= itemCartao.Valor;
            regCartao.SalvoEm = DateTime.UtcNow;
            await _registroRepo.AtualizarAsync(regCartao);
            // Mesma garantia das outras mutações de saldo deste service.
            var contaCartaoDesvinculo = await _contaRepo.ObterPorIdAsync(pagamento.ContaCartaoId);
            if (contaCartaoDesvinculo != null)
                await RegistroService.RecalcularContaInteiraAsync(_registroRepo, pagamento.ContaCartaoId, contaCartaoDesvinculo.SaldoInicial);
        }

        await _pagamentoRepo.RemoverAsync(pagamento);
        if (transacao != null) await transacao.CommitAsync();

        await _auditService.LogAsync(pagamento.ClienteId, usuarioLogadoId, "PagamentoFatura", "Desvincular",
            pagamento.Id.ToString(), JsonSerializer.Serialize(MapToDto(pagamento, string.Empty, string.Empty)), null);
    }

    // Item 9 + Money Vision ("Conquistei → Cartão parcelado duplica a compra"): compra parcelada
    // lançada direto no cartão. Só a parcela 1 (e as que já venceram) vira lançamento realizado —
    // na fatura REAL do banco escolhido, nunca numa fatura sem banco. As futuras ficam previstas em
    // Contas a Pagar (mesmo formato da detecção na importação: ParcelamentoId + NumeroParcela) e não
    // entram no saldo nem no DRE até a fatura real daquele mês chegar e substituir cada uma.
    public async Task<Guid> LancarComprasParceladaAsync(
        Guid contaCartaoId, Guid usuarioLogadoId, string perfil, LancarCompraParceladaDto dto, Guid? origemMetaId = null)
    {
        var conta = await ObterCartaoOuFalharAsync(contaCartaoId);
        VerificarAcesso(conta.ClienteId, usuarioLogadoId, perfil);
        if (!conta.Ativa)
            throw new ApiException(400, CodigoRetorno.CONTA_INATIVA, "O cartão deve estar ativo.");
        if (dto.QuantidadeParcelas < 2)
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Informe ao menos 2 parcelas.", "quantidadeParcelas");
        if (dto.ValorParcela is <= 0)
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Informe um valor de parcela maior que zero.", "valorParcela");
        if (!dto.ValorParcela.HasValue && dto.ValorTotal <= 0)
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Informe um valor total maior que zero.", "valorTotal");
        if (string.IsNullOrWhiteSpace(dto.Categoria))
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Informe a categoria da compra.", "categoria");

        var banco = await ResolverBancoAsync(conta, dto.Banco);
        var tipoCusto = (await _categoriaRepo.ListarTodasPorClienteAsync(conta.ClienteId))
            .ToDictionary(c => c.Nome, c => c.Tipo)
            .GetValueOrDefault(dto.Categoria);

        var valores = DividirParcelas(dto.ValorParcela, dto.ValorTotal, dto.QuantidadeParcelas);
        var vencimentoPrimeira = dto.DataPrimeiraParcela ?? ProximoVencimento(conta, dto.Data);
        var hoje = DataLocalHelper.Hoje(_timeProvider.GetUtcNow().UtcDateTime);

        var parcelamento = await _parcelamentoRepo.AdicionarAsync(new Parcelamento
        {
            Id = Guid.NewGuid(), ClienteId = conta.ClienteId, ContaCartaoId = conta.Id,
            DescricaoBase = dto.Descricao.Trim(), Categoria = dto.Categoria, ValorParcela = valores[0],
            TotalParcelas = dto.QuantidadeParcelas, DataPrimeira = vencimentoPrimeira, ValorTotal = valores.Sum(),
            MetaId = origemMetaId, Status = "Ativo", CriadoEm = DateTime.UtcNow,
        });

        var faturasDaConta = await _faturaRepo.ListarPorContaAsync(conta.Id);
        var ultimaRealizada = 0;
        for (var i = 0; i < dto.QuantidadeParcelas; i++)
        {
            var numero = i + 1;
            var vencimento = vencimentoPrimeira.AddMonths(i);
            var descricao = $"{dto.Descricao.Trim()} - Parcela {numero}/{dto.QuantidadeParcelas}";

            // A parcela 1 sempre acontece (é a compra); as seguintes só quando a fatura já venceu.
            if (numero == 1 || vencimento <= hoje)
            {
                ultimaRealizada = numero;
                var fatura = await ResolverOuCriarFaturaAsync(conta, banco, vencimento, faturasDaConta);
                // Mesma regra da importação (ReancorarParcelasNaFatura): parcela 1 na data da
                // compra, parcela N > 1 na data da cobrança, guardando a data original.
                var dataLancamento = numero == 1 ? dto.Data : vencimento;

                var (registro, novo) = await RegistroDiaHelper.ResolverOuCriarAsync(_registroRepo, conta, dataLancamento);
                registro.Saidas = new List<ItemFinanceiroSaida>(registro.Saidas)
                {
                    new()
                    {
                        Id = Guid.NewGuid(), Descricao = descricao, Valor = valores[i], Categoria = dto.Categoria,
                        TipoCusto = tipoCusto, ParcelamentoId = parcelamento.Id, NumeroParcela = numero,
                        TotalParcelas = dto.QuantidadeParcelas, OrigemMetaId = origemMetaId, FaturaId = fatura.Id,
                        DataCompraOriginal = numero == 1 ? null : dto.Data,
                    },
                };
                registro.SaldoFinal -= valores[i];
                registro.SalvoEm = DateTime.UtcNow;
                await RegistroDiaHelper.PersistirAsync(_registroRepo, registro, novo);

                // Mesma garantia do Caixa manual (item 2): se já havia algum registro futuro nesta
                // conta depois desta parcela, o Inicio/SaldoFinal dele precisa refletir o novo saldo.
                var registrosDaConta = await _registroRepo.ListarPorContaAsync(contaCartaoId);
                await RegistroService.RecalcularDiasSeguintesAsync(
                    _registroRepo, contaCartaoId, dataLancamento, registro.SaldoFinal, registrosDaConta);
                continue;
            }

            var (registroFuturo, novoFuturo) = await RegistroDiaHelper.ResolverOuCriarAsync(_registroRepo, conta, vencimento);
            registroFuturo.ContasPagar = new List<ContaProvisionada>(registroFuturo.ContasPagar)
            {
                new()
                {
                    Id = Guid.NewGuid(), Descricao = descricao, Valor = valores[i], DataVencimento = vencimento,
                    Categoria = dto.Categoria, ContaBancariaId = conta.Id, ParcelamentoId = parcelamento.Id,
                    NumeroParcela = numero, OrigemMetaId = origemMetaId,
                },
            };
            registroFuturo.SalvoEm = DateTime.UtcNow;
            await RegistroDiaHelper.PersistirAsync(_registroRepo, registroFuturo, novoFuturo);
        }

        if (ultimaRealizada == dto.QuantidadeParcelas)
        {
            parcelamento.Status = "Quitado";
            await _parcelamentoRepo.AtualizarAsync(parcelamento);
        }

        await _auditService.LogAsync(conta.ClienteId, usuarioLogadoId, "ItemFinanceiroSaida", "LancarParcelado",
            parcelamento.Id.ToString(), null,
            JsonSerializer.Serialize(new { dto.Descricao, parcelamento.ValorTotal, dto.QuantidadeParcelas, dto.Data, dto.Categoria, Banco = banco }));

        return parcelamento.Id;
    }

    // Última parcela absorve o resto do arredondamento — a soma bate exatamente com o valor total.
    // Com o valor da parcela informado, todas são iguais (é o que o banco cobra de verdade).
    internal static List<decimal> DividirParcelas(decimal? valorParcela, decimal valorTotal, int quantidade)
    {
        if (valorParcela.HasValue) return Enumerable.Repeat(valorParcela.Value, quantidade).ToList();

        var valor = Math.Round(valorTotal / quantidade, 2);
        var valores = Enumerable.Repeat(valor, quantidade - 1).ToList();
        valores.Add(valorTotal - valor * (quantidade - 1));
        return valores;
    }

    private async Task<string> ResolverBancoAsync(ContaBancaria conta, string? banco)
    {
        if (!string.IsNullOrWhiteSpace(banco)) return banco.Trim();

        var usados = (await _faturaRepo.ListarPorContaAsync(conta.Id))
            .Select(f => f.Banco).Where(b => !string.IsNullOrWhiteSpace(b))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return usados.Count switch
        {
            1 => usados[0],
            // Cartão sem nenhuma fatura ainda: o nome da conta é o melhor palpite de emissor.
            0 => conta.Nome,
            _ => throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS,
                $"Informe o banco do cartão ({string.Join(", ", usados)}).", "banco"),
        };
    }

    // Mesma identidade da importação (banco + competência "yyyy-MM" do vencimento): a fatura real
    // que chegar depois reaproveita esta em vez de criar uma segunda pro mesmo mês.
    private async Task<Fatura> ResolverOuCriarFaturaAsync(
        ContaBancaria conta, string banco, DateOnly vencimento, List<Fatura> faturasDaConta)
    {
        var competencia = $"{vencimento.Year:D4}-{vencimento.Month:D2}";
        var existente = faturasDaConta.FirstOrDefault(f =>
            string.Equals(f.Banco, banco, StringComparison.OrdinalIgnoreCase) && f.Competencia == competencia);
        if (existente != null) return existente;

        var nova = await _faturaRepo.AdicionarAsync(new Fatura
        {
            Id = Guid.NewGuid(), ClienteId = conta.ClienteId, ContaBancariaId = conta.Id, Banco = banco,
            Competencia = competencia, DataVencimento = vencimento, CriadoEm = DateTime.UtcNow,
        });
        faturasDaConta.Add(nova);
        return nova;
    }

    private static DateOnly ProximoVencimento(ContaBancaria conta, DateOnly dataCompra)
    {
        var competencia = ObterCompetencia(dataCompra, conta.DiaFechamento);
        return ObterDatasCiclo(competencia, conta.DiaFechamento, conta.DiaVencimento).Vencimento;
    }

    // Money Vision: "faturas de cartão — pagamento não abate" (item 5). O usuário já tinha pago a
    // fatura transferindo dinheiro pra conta do cartão (o saldo real já refletia isso), mas nunca
    // clicou "vincular pagamento" — a fatura específica continuava com valorPago=0, mesmo a dívida
    // real já tendo baixado. Procura automaticamente, entre fechamento e vencimento+10 dias, UMA
    // transferência pro cartão cujo valor bate com o saldo devedor restante, e vincula sem criar
    // nenhum lançamento novo (a transferência já existe e já afetou o saldo — só passa a contar
    // pro total desta fatura). Nunca decide sozinho se houver mais de uma candidata.
    public async Task<bool> AutoVincularPagamentoPorTransferenciaAsync(Guid contaCartaoId, Guid faturaId) =>
        (await AutoVincularPagamentosAsync(contaCartaoId)).Contains(faturaId);

    // Cada transferência pro cartão ainda sem fatura vai pra fatura que a regra do vencimento
    // escolher (EscolherFaturaDoPagamento). Nunca cria lançamento; ambíguo fica como está.
    public async Task<List<Guid>> AutoVincularPagamentosAsync(Guid contaCartaoId)
    {
        var contaCartao = await ObterCartaoOuFalharAsync(contaCartaoId);
        var vinculadas = new List<Guid>();
        var transferencias = (await _transferenciaRepo.ListarPorClienteAsync(contaCartao.ClienteId) ?? new())
            .Where(t => t.ContaDestinoId == contaCartaoId).OrderBy(t => t.Data).ToList();
        var nomesContas = new Dictionary<Guid, string?>();

        foreach (var transferencia in transferencias)
        {
            var registro = await _registroRepo.ObterPorContaEDataAsync(contaCartaoId, transferencia.Data);
            var item = registro?.Entradas.FirstOrDefault(e => e.TransferenciaId == transferencia.Id && !e.PagamentoFaturaId.HasValue);
            if (registro == null || item == null) continue;

            if (!nomesContas.TryGetValue(transferencia.ContaOrigemId, out var nomeOrigem))
                nomesContas[transferencia.ContaOrigemId] = nomeOrigem = (await _contaRepo.ObterPorIdAsync(transferencia.ContaOrigemId))?.Nome;
            var abertas = (await ListarFaturasInternoAsync(contaCartao)).Where(f => f.SaldoDevedor > ToleranciaQuitacao);
            var fatura = EscolherFaturaDoPagamento(abertas, transferencia.Data, item.Valor, nomeOrigem);
            if (fatura == null) continue;

            await VincularEntradaDoCartaoAsync(contaCartao, registro, item, transferencia.ContaOrigemId, fatura.Competencia, fatura.Id);
            vinculadas.Add(fatura.Id!.Value);
        }
        return vinculadas;
    }

    // Pagamento já vinculado a uma fatura que a regra do vencimento não escolheria (ex.: +1.890,70
    // de 05/11 na Nubank 2026-09, que vence em 28/09) passa pra fatura certa — se houver uma só.
    public async Task<List<(PagamentoFatura Pagamento, string De, string Para)>> ReapontarPagamentosAsync(Guid contaCartaoId, bool confirmar)
    {
        var contaCartao = await ObterCartaoOuFalharAsync(contaCartaoId);
        var mudancas = new List<(PagamentoFatura, string, string)>();
        foreach (var pagamento in (await _pagamentoRepo.ListarPorContaCartaoAsync(contaCartaoId)).Where(p => p.FaturaId.HasValue).OrderBy(p => p.Data).ToList())
        {
            var registros = (await _registroRepo.ListarPorContaAsync(contaCartaoId)).Where(r => !r.Excluido).ToList();
            var outros = (await _pagamentoRepo.ListarPorContaCartaoAsync(contaCartaoId)).Where(p => p.Id != pagamento.Id).ToList();
            var semEste = CalcularFaturas(contaCartao, registros, outros, await _faturaRepo.ListarPorContaAsync(contaCartaoId), DataLocalHelper.Hoje());
            var atual = semEste.FirstOrDefault(f => f.Id == pagamento.FaturaId);
            if (atual != null && pagamento.Data >= atual.DataVencimento.AddDays(-5) && pagamento.Data <= atual.DataVencimento.AddDays(10))
                continue; // já está numa fatura do ciclo certo

            var nomeOrigem = (await _contaRepo.ObterPorIdAsync(pagamento.ContaOrigemId))?.Nome;
            var certa = EscolherFaturaDoPagamento(semEste, pagamento.Data, pagamento.ValorPago, nomeOrigem);
            if (certa == null || certa.Id == pagamento.FaturaId) continue;

            mudancas.Add((pagamento, $"{atual?.Banco} {pagamento.Competencia}".Trim(), $"{certa.Banco} {certa.Competencia}".Trim()));
            if (!confirmar) continue;
            await MoverPagamentoParaFaturaAsync(contaCartao, pagamento, certa);
        }
        return mudancas;
    }

    private async Task MoverPagamentoParaFaturaAsync(ContaBancaria contaCartao, PagamentoFatura pagamento, FaturaCartaoDto fatura)
    {
        var competenciaAntiga = pagamento.Competencia;
        pagamento.FaturaId = fatura.Id;
        pagamento.Competencia = fatura.Competencia;
        await _pagamentoRepo.AtualizarAsync(pagamento);

        // A descrição gerada pelo app ("Pagamento fatura 2026-09") acompanha a fatura nova.
        foreach (var contaId in new[] { pagamento.ContaCartaoId, pagamento.ContaOrigemId })
        {
            var registro = await _registroRepo.ObterPorContaEDataAsync(contaId, pagamento.Data);
            if (registro == null) continue;
            var alterou = false;
            foreach (var e in registro.Entradas.Where(e => e.PagamentoFaturaId == pagamento.Id && e.Descricao.Contains(competenciaAntiga)))
            { e.Descricao = e.Descricao.Replace(competenciaAntiga, fatura.Competencia); alterou = true; }
            foreach (var sd in registro.Saidas.Where(sd => sd.PagamentoFaturaId == pagamento.Id && sd.Descricao.Contains(competenciaAntiga)))
            { sd.Descricao = sd.Descricao.Replace(competenciaAntiga, fatura.Competencia); alterou = true; }
            if (!alterou) continue;
            registro.Entradas = new List<ItemFinanceiro>(registro.Entradas);
            registro.Saidas = new List<ItemFinanceiroSaida>(registro.Saidas);
            registro.SalvoEm = DateTime.UtcNow;
            await _registroRepo.AtualizarAsync(registro);
        }
    }

    // Money Vision ("fatura 'Não informado' 2026-09"): define o banco de uma fatura. A fatura
    // virtual (compras sem fatura real) vira uma fatura real daquele banco. Se o banco já tem a
    // fatura do mesmo mês, as duas viram uma.
    public async Task DefinirBancoAsync(Guid contaCartaoId, DefinirBancoFaturaDto dto, Guid usuarioLogadoId, string perfil)
    {
        var contaCartao = await ObterCartaoOuFalharAsync(contaCartaoId);
        VerificarAcesso(contaCartao.ClienteId, usuarioLogadoId, perfil);
        if (string.IsNullOrWhiteSpace(dto.Banco))
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Informe o banco da fatura.", "banco");
        var banco = dto.Banco.Trim();
        var faturas = await _faturaRepo.ListarPorContaAsync(contaCartaoId);

        Fatura fatura;
        if (dto.FaturaId.HasValue)
        {
            fatura = faturas.FirstOrDefault(f => f.Id == dto.FaturaId)
                ?? throw new ApiException(404, CodigoRetorno.REGISTRO_NAO_ENCONTRADO, "Fatura não encontrada.");
            fatura.Banco = banco;
            await _faturaRepo.AtualizarAsync(fatura);
        }
        else
        {
            var virtual_ = EncontrarFatura(await ListarFaturasInternoAsync(contaCartao), null, dto.Competencia);
            fatura = await _faturaRepo.AdicionarAsync(new Fatura
            {
                Id = Guid.NewGuid(), ClienteId = contaCartao.ClienteId, ContaBancariaId = contaCartaoId, Banco = banco,
                Competencia = virtual_.Competencia, DataFechamento = virtual_.DataFechamento, DataVencimento = virtual_.DataVencimento,
                CriadoEm = DateTime.UtcNow,
            });
            foreach (var registro in (await _registroRepo.ListarPorContaAsync(contaCartaoId)).Where(r => !r.Excluido))
            {
                var compras = registro.Saidas.Where(sd => !sd.FaturaId.HasValue && sd.TipoCusto != LancamentoFiltro.TipoPagamentoFatura
                    && ObterCompetencia(registro.Data, contaCartao.DiaFechamento) == virtual_.Competencia).ToList();
                if (compras.Count == 0) continue;
                foreach (var c in compras) c.FaturaId = fatura.Id;
                registro.Saidas = new List<ItemFinanceiroSaida>(registro.Saidas);
                registro.SalvoEm = DateTime.UtcNow;
                await _registroRepo.AtualizarAsync(registro);
            }
            foreach (var p in (await _pagamentoRepo.ListarPorContaCartaoAsync(contaCartaoId)).Where(p => !p.FaturaId.HasValue && p.Competencia == virtual_.Competencia))
            {
                p.FaturaId = fatura.Id;
                await _pagamentoRepo.AtualizarAsync(p);
            }
        }

        var mesma = faturas.FirstOrDefault(f => f.Id != fatura.Id && MesmoBanco(f.Banco, banco)
            && (f.Competencia == fatura.Competencia
                || (f.DataVencimento.Year, f.DataVencimento.Month) == (fatura.DataVencimento.Year, fatura.DataVencimento.Month)));
        if (mesma != null) await MesclarFaturasAsync(contaCartaoId, mesma.Id, fatura.Id);

        await _auditService.LogAsync(contaCartao.ClienteId, usuarioLogadoId, "Fatura", "DefinirBanco",
            (mesma ?? fatura).Id.ToString(), null, JsonSerializer.Serialize(new { banco, dto.Competencia }));
    }

    // Núcleo do vínculo de uma transferência que já chegou no cartão: nenhum lançamento novo, nenhum
    // saldo muda — a entrada só passa a contar pro pago da fatura.
    private async Task<PagamentoFatura> VincularEntradaDoCartaoAsync(
        ContaBancaria contaCartao, RegistroDiario registro, ItemFinanceiro item, Guid contaOrigemId, string competencia, Guid? faturaId)
    {
        var pagamentoId = Guid.NewGuid();
        item.PagamentoFaturaId = pagamentoId;
        registro.Entradas = new List<ItemFinanceiro>(registro.Entradas);
        registro.SalvoEm = DateTime.UtcNow;
        await _registroRepo.AtualizarAsync(registro);

        return await _pagamentoRepo.AdicionarAsync(new PagamentoFatura
        {
            Id = pagamentoId, ClienteId = contaCartao.ClienteId, ContaCartaoId = contaCartao.Id,
            ContaOrigemId = contaOrigemId, Competencia = competencia, FaturaId = faturaId,
            ValorPago = item.Valor, Data = registro.Data, CriadoEm = DateTime.UtcNow,
        });
    }

    public async Task<PagamentoFaturaDto> VincularPagamentoExistenteAsync(
        Guid contaCartaoId, VincularPagamentoExistenteDto dto, Guid usuarioLogadoId, string perfil)
    {
        var contaCartao = await ObterCartaoOuFalharAsync(contaCartaoId);
        VerificarAcesso(contaCartao.ClienteId, usuarioLogadoId, perfil);
        var fatura = EncontrarFatura(await ListarFaturasInternoAsync(contaCartao), dto.FaturaId, dto.Competencia);

        var registro = await _registroRepo.ObterPorContaEDataAsync(contaCartaoId, dto.Data);
        var item = registro?.Entradas.FirstOrDefault(e => e.Id == dto.LancamentoId)
            ?? throw new ApiException(404, CodigoRetorno.REGISTRO_NAO_ENCONTRADO, "Lançamento não encontrado.");
        if (item.PagamentoFaturaId.HasValue)
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Este pagamento já está vinculado a uma fatura.");
        var transferencia = item.TransferenciaId.HasValue ? await _transferenciaRepo.ObterPorIdAsync(item.TransferenciaId.Value) : null;
        if (transferencia == null)
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS,
                "Só dá para vincular um pagamento que saiu de outra conta (transferência para o cartão).");

        var pagamento = await VincularEntradaDoCartaoAsync(contaCartao, registro!, item, transferencia.ContaOrigemId, fatura.Competencia, fatura.Id);
        var contaOrigem = await _contaRepo.ObterPorIdAsync(transferencia.ContaOrigemId);
        var resultado = MapToDto(pagamento, contaCartao.Nome, contaOrigem?.Nome ?? string.Empty);
        await _auditService.LogAsync(contaCartao.ClienteId, usuarioLogadoId, "PagamentoFatura", "Vincular",
            pagamento.Id.ToString(), null, JsonSerializer.Serialize(resultado));
        return resultado;
    }

    public async Task<PagamentoFaturaDto> InformarOrigemPagamentoAsync(
        Guid pagamentoId, InformarOrigemPagamentoDto dto, Guid usuarioLogadoId, string perfil)
    {
        var pagamento = await _pagamentoRepo.ObterPorIdAsync(pagamentoId)
            ?? throw new ApiException(404, CodigoRetorno.PAGAMENTO_FATURA_NAO_ENCONTRADO, "Pagamento não encontrado.");
        VerificarAcesso(pagamento.ClienteId, usuarioLogadoId, perfil);
        var contaCartao = await ObterCartaoOuFalharAsync(pagamento.ContaCartaoId);
        var contaOrigem = dto.ContaOrigemId == Guid.Empty ? null : await _contaRepo.ObterPorIdAsync(dto.ContaOrigemId);
        if (contaOrigem == null || contaOrigem.ClienteId != pagamento.ClienteId || contaOrigem.Tipo == "CartaoCredito")
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Escolha a conta de onde saiu o pagamento.", "contaOrigemId");
        if (!await SemOrigemAsync(pagamento))
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Este pagamento já tem conta de origem.");

        await using var transacao = _context.Database.IsRelational()
            ? await _context.Database.BeginTransactionAsync()
            : null;

        var vizinha = (await _registroRepo.ListarPorContaAsync(contaOrigem.Id))
            .Where(r => !r.Excluido && Math.Abs(r.Data.DayNumber - pagamento.Data.DayNumber) <= 3
                && r.Saidas.Any(sd => SaidaSoltaDoMesmoValor(sd, pagamento.ValorPago)))
            .OrderBy(r => Math.Abs(r.Data.DayNumber - pagamento.Data.DayNumber)).FirstOrDefault();
        if (vizinha != null && vizinha.Data != pagamento.Data)
            await MoverLadoDoCartaoAsync(pagamento, pagamento.ContaOrigemId, vizinha.Data);
        var (regOrigem, novo) = await RegistroDiaHelper.ResolverOuCriarAsync(_registroRepo, contaOrigem, pagamento.Data);
        var existente = regOrigem.Saidas.FirstOrDefault(s => SaidaSoltaDoMesmoValor(s, pagamento.ValorPago));
        if (existente != null)
        {
            // O dinheiro já tinha saído (o extrato trouxe a linha): só reata.
            MarcarComoPagamento(existente, pagamento.Id);
            regOrigem.Saidas = new List<ItemFinanceiroSaida>(regOrigem.Saidas);
        }
        else
        {
            regOrigem.Saidas = new List<ItemFinanceiroSaida>(regOrigem.Saidas)
            {
                new()
                {
                    Id = Guid.NewGuid(), Descricao = $"Pagamento fatura {pagamento.Competencia} — {contaCartao.Nome}",
                    Valor = pagamento.ValorPago, Categoria = "Pagamento de fatura", TipoCusto = LancamentoFiltro.TipoPagamentoFatura,
                    PagamentoFaturaId = pagamento.Id,
                },
            };
            regOrigem.SaldoFinal -= pagamento.ValorPago;
        }
        regOrigem.SalvoEm = DateTime.UtcNow;
        await RegistroDiaHelper.PersistirAsync(_registroRepo, regOrigem, novo);
        if (existente == null)
        {
            var registrosDaOrigem = await _registroRepo.ListarPorContaAsync(contaOrigem.Id);
            await RegistroService.RecalcularDiasSeguintesAsync(_registroRepo, contaOrigem.Id, pagamento.Data, regOrigem.SaldoFinal, registrosDaOrigem);
        }

        var antes = JsonSerializer.Serialize(new { pagamento.ContaOrigemId });
        pagamento.ContaOrigemId = contaOrigem.Id;
        await _pagamentoRepo.AtualizarAsync(pagamento);
        if (transacao != null) await transacao.CommitAsync();

        var resultado = MapToDto(pagamento, contaCartao.Nome, contaOrigem.Nome);
        await _auditService.LogAsync(pagamento.ClienteId, usuarioLogadoId, "PagamentoFatura", "InformarOrigem",
            pagamento.Id.ToString(), antes, JsonSerializer.Serialize(resultado));
        return resultado;
    }

    public async Task<bool> ExcluirPagamentoAsync(Guid pagamentoId, Guid usuarioLogadoId, string perfil)
    {
        var pagamento = await _pagamentoRepo.ObterPorIdAsync(pagamentoId);
        if (pagamento == null) return false;
        VerificarAcesso(pagamento.ClienteId, usuarioLogadoId, perfil);

        await using var transacao = _context.Database.IsRelational()
            ? await _context.Database.BeginTransactionAsync()
            : null;

        foreach (var (contaId, saida) in new[] { (pagamento.ContaOrigemId, true), (pagamento.ContaCartaoId, false) })
        {
            var registro = await _registroRepo.ObterPorContaEDataAsync(contaId, pagamento.Data);
            if (registro == null) continue;
            decimal efeito;
            if (saida)
            {
                var item = registro.Saidas.FirstOrDefault(s => s.PagamentoFaturaId == pagamento.Id);
                if (item == null) continue;
                if (item.FitId != null)
                {
                    // Linha que veio do extrato existe no banco: só deixa de ser pagamento de fatura.
                    item.PagamentoFaturaId = null;
                    item.TipoCusto = null;
                    item.Categoria = string.Empty;
                    item.PendenteCategorizacao = true;
                    registro.Saidas = new List<ItemFinanceiroSaida>(registro.Saidas);
                    efeito = 0m;
                }
                else
                {
                    registro.Saidas = registro.Saidas.Where(s => s.Id != item.Id).ToList();
                    efeito = item.Valor;
                }
            }
            else
            {
                var item = registro.Entradas.FirstOrDefault(e => e.PagamentoFaturaId == pagamento.Id);
                if (item == null || item.TransferenciaId.HasValue) continue; // ponta de transferência: o TransferenciaService cuida
                registro.Entradas = registro.Entradas.Where(e => e.Id != item.Id).ToList();
                efeito = -item.Valor;
            }
            registro.SaldoFinal += efeito;
            registro.SalvoEm = DateTime.UtcNow;
            await _registroRepo.AtualizarAsync(registro);
            var registrosDaConta = await _registroRepo.ListarPorContaAsync(contaId);
            await RegistroService.RecalcularDiasSeguintesAsync(_registroRepo, contaId, registro.Data, registro.SaldoFinal, registrosDaConta);
        }

        await _pagamentoRepo.RemoverAsync(pagamento);
        if (transacao != null) await transacao.CommitAsync();

        await _auditService.LogAsync(pagamento.ClienteId, usuarioLogadoId, "PagamentoFatura", "Exclusao",
            pagamento.Id.ToString(), JsonSerializer.Serialize(MapToDto(pagamento, string.Empty, string.Empty)), null);
        return true;
    }

    public async Task JuntarFaturasAsync(Guid contaCartaoId, JuntarFaturasDto dto, Guid usuarioLogadoId, string perfil)
    {
        var contaCartao = await ObterCartaoOuFalharAsync(contaCartaoId);
        VerificarAcesso(contaCartao.ClienteId, usuarioLogadoId, perfil);
        var faturas = await _faturaRepo.ListarPorContaAsync(contaCartaoId);
        var manter = faturas.FirstOrDefault(f => f.Id == dto.FaturaMantidaId);
        var remover = faturas.FirstOrDefault(f => f.Id == dto.FaturaRemovidaId);
        if (manter == null || remover == null || manter.Id == remover.Id)
            throw new ApiException(404, CodigoRetorno.REGISTRO_NAO_ENCONTRADO, "Fatura não encontrada.");
        if (!MesmoBanco(manter.Banco, remover.Banco))
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Só dá para juntar faturas do mesmo banco.");

        await MesclarFaturasAsync(contaCartaoId, manter.Id, remover.Id);
        await AutoVincularPagamentoPorTransferenciaAsync(contaCartaoId, manter.Id);
        await _auditService.LogAsync(contaCartao.ClienteId, usuarioLogadoId, "Fatura", "Juntar",
            manter.Id.ToString(), JsonSerializer.Serialize(new { remover.Id, remover.Competencia }), null);
    }

    // Compras e pagamentos da removida passam pra mantida; a removida some.
    public async Task MesclarFaturasAsync(Guid contaCartaoId, Guid faturaMantidaId, Guid faturaRemovidaId)
    {
        var remover = await _faturaRepo.ObterPorIdAsync(faturaRemovidaId);
        if (remover == null) return;

        foreach (var registro in (await _registroRepo.ListarPorContaAsync(contaCartaoId)).Where(r => r.Saidas.Any(s => s.FaturaId == faturaRemovidaId)))
        {
            foreach (var item in registro.Saidas.Where(s => s.FaturaId == faturaRemovidaId))
                item.FaturaId = faturaMantidaId;
            registro.Saidas = new List<ItemFinanceiroSaida>(registro.Saidas);
            registro.SalvoEm = DateTime.UtcNow;
            await _registroRepo.AtualizarAsync(registro);
        }
        foreach (var pagamento in (await _pagamentoRepo.ListarPorContaCartaoAsync(contaCartaoId)).Where(p => p.FaturaId == faturaRemovidaId))
        {
            pagamento.FaturaId = faturaMantidaId;
            await _pagamentoRepo.AtualizarAsync(pagamento);
        }
        await _faturaRepo.RemoverAsync(remover);
    }

    public async Task<List<PagamentoFatura>> ListarPagamentosSemOrigemAsync(Guid contaCartaoId)
    {
        var semOrigem = new List<PagamentoFatura>();
        foreach (var pagamento in await _pagamentoRepo.ListarPorContaCartaoAsync(contaCartaoId))
            if (await SemOrigemAsync(pagamento)) semOrigem.Add(pagamento);
        return semOrigem;
    }

    // Reata quando a saída do mesmo valor está solta numa conta do cliente (até 3 dias de
    // diferença, uma só). Sem ela, não apaga: o usuário diz na tela de onde saiu ou exclui.
    public async Task<bool> RepararPagamentoSemOrigemAsync(PagamentoFatura pagamento)
    {
        var contas = (await _contaRepo.ListarPorClienteAsync(pagamento.ClienteId)).Where(c => c.Tipo != "CartaoCredito").ToList();
        var candidatas = new List<(RegistroDiario Registro, ItemFinanceiroSaida Saida, ContaBancaria Conta)>();
        foreach (var conta in contas)
            foreach (var registro in (await _registroRepo.ListarPorContaAsync(conta.Id))
                         .Where(r => !r.Excluido && Math.Abs(r.Data.DayNumber - pagamento.Data.DayNumber) <= 3))
                candidatas.AddRange(registro.Saidas.Where(sd => SaidaSoltaDoMesmoValor(sd, pagamento.ValorPago)).Select(sd => (registro, sd, conta)));
        if (candidatas.Count != 1) return false;

        var (regOrigem, perdida, contaOrigem) = candidatas[0];
        MarcarComoPagamento(perdida, pagamento.Id);
        regOrigem.Saidas = new List<ItemFinanceiroSaida>(regOrigem.Saidas);
        regOrigem.SalvoEm = DateTime.UtcNow;
        await _registroRepo.AtualizarAsync(regOrigem);

        if (pagamento.ContaOrigemId != contaOrigem.Id || pagamento.Data != regOrigem.Data)
            await MoverLadoDoCartaoAsync(pagamento, contaOrigem.Id, regOrigem.Data);
        return true;
    }

    // O pagamento passa a valer na data/conta da saída real; a entrada no cartão acompanha a data.
    private async Task MoverLadoDoCartaoAsync(PagamentoFatura pagamento, Guid contaOrigemId, DateOnly data)
    {
        if (pagamento.Data != data)
        {
            var antes = await _registroRepo.ObterPorContaEDataAsync(pagamento.ContaCartaoId, pagamento.Data);
            var entrada = antes?.Entradas.FirstOrDefault(e => e.PagamentoFaturaId == pagamento.Id);
            var contaCartao = await _contaRepo.ObterPorIdAsync(pagamento.ContaCartaoId);
            if (antes != null && entrada != null && contaCartao != null)
            {
                antes.Entradas = antes.Entradas.Where(e => e.Id != entrada.Id).ToList();
                antes.SalvoEm = DateTime.UtcNow;
                await _registroRepo.AtualizarAsync(antes);
                var (depois, novo) = await RegistroDiaHelper.ResolverOuCriarAsync(_registroRepo, contaCartao, data);
                depois.Entradas = new List<ItemFinanceiro>(depois.Entradas) { entrada };
                depois.SalvoEm = DateTime.UtcNow;
                await RegistroDiaHelper.PersistirAsync(_registroRepo, depois, novo);
                await RegistroService.RecalcularContaInteiraAsync(_registroRepo, contaCartao.Id, contaCartao.SaldoInicial);
            }
        }
        pagamento.ContaOrigemId = contaOrigemId;
        pagamento.Data = data;
        await _pagamentoRepo.AtualizarAsync(pagamento);
    }

    // Sem origem = a entrada no cartão existe, não é ponta de transferência e nenhuma saída na conta
    // de origem carrega o mesmo pagamento. Sem a entrada no cartão não há dinheiro aparecendo.
    private async Task<bool> SemOrigemAsync(PagamentoFatura pagamento)
    {
        var regCartao = await _registroRepo.ObterPorContaEDataAsync(pagamento.ContaCartaoId, pagamento.Data);
        var entrada = regCartao?.Entradas.FirstOrDefault(e => e.PagamentoFaturaId == pagamento.Id);
        if (entrada == null || entrada.TransferenciaId.HasValue) return false;
        var regOrigem = await _registroRepo.ObterPorContaEDataAsync(pagamento.ContaOrigemId, pagamento.Data);
        return regOrigem == null || regOrigem.Excluido || !regOrigem.Saidas.Any(s => s.PagamentoFaturaId == pagamento.Id);
    }

    private static bool SaidaSoltaDoMesmoValor(ItemFinanceiroSaida s, decimal valor) =>
        !s.TransferenciaId.HasValue && !s.PagamentoFaturaId.HasValue && Math.Abs(s.Valor - valor) <= ToleranciaQuitacao;

    private static void MarcarComoPagamento(ItemFinanceiroSaida s, Guid pagamentoId)
    {
        s.PagamentoFaturaId = pagamentoId;
        s.TipoCusto = LancamentoFiltro.TipoPagamentoFatura;
        s.Categoria = "Pagamento de fatura";
        s.PendenteCategorizacao = false;
    }

    private static bool MesmoBanco(string a, string b) =>
        string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static FaturaCartaoDto EncontrarFatura(List<FaturaCartaoDto> faturas, Guid? faturaId, string competencia) =>
        (faturaId.HasValue
            ? faturas.FirstOrDefault(f => f.Id == faturaId)
            : faturas.FirstOrDefault(f => f.Id == null && f.Competencia == competencia))
        ?? throw new ApiException(404, CodigoRetorno.REGISTRO_NAO_ENCONTRADO, "Fatura não encontrada.");

    // Money Vision: "parcelamentos que já existem não aparecem" (item 5) — "Procurar parcelamentos".
    // Compras importadas ANTES da detecção de parcelamento existir nunca ganharam ParcelamentoId
    // (ver ParcelaDescricaoParser) — varre essas compras, resolve/cria o Parcelamento de cada uma
    // (ProcessarParcelaDetectadaAsync, o MESMO caminho usado numa importação nova, que também gera
    // as parcelas futuras como previstas em Contas a Pagar) e grava o vínculo retroativamente.
    // Nunca derruba a varredura inteira por uma linha só — isola e segue (mesma garantia do import).
    public async Task<DeteccaoRetroativaParcelamentoResultDto> DetectarParcelamentosRetroativamenteAsync(
        Guid contaCartaoId, Guid usuarioLogadoId, string perfil)
    {
        var contaCartao = await ObterCartaoOuFalharAsync(contaCartaoId);
        VerificarAcesso(contaCartao.ClienteId, usuarioLogadoId, perfil);

        var registros = (await _registroRepo.ListarPorContaAsync(contaCartaoId)).Where(r => !r.Excluido).OrderBy(r => r.Data).ToList();
        var faturasCache = new Dictionary<Guid, Fatura>();
        var resumoPorParcelamento = new Dictionary<Guid, ParcelamentoEncontradoRetroativamenteDto>();

        foreach (var registro in registros)
        {
            var alterou = false;
            foreach (var item in registro.Saidas.Where(s => !s.ParcelamentoId.HasValue))
            {
                var parcelaDetectada = ParcelaDescricaoParser.TentarExtrair(item.Descricao);
                if (parcelaDetectada == null) continue;

                var dataVencimentoFatura = registro.Data;
                if (item.FaturaId.HasValue)
                {
                    if (!faturasCache.TryGetValue(item.FaturaId.Value, out var fatura))
                    {
                        fatura = await _faturaRepo.ObterPorIdAsync(item.FaturaId.Value);
                        if (fatura != null) faturasCache[item.FaturaId.Value] = fatura;
                    }
                    if (fatura != null) dataVencimentoFatura = fatura.DataVencimento;
                }

                Parcelamento parcelamento;
                try
                {
                    parcelamento = await _parcelamentoDeteccaoService.ProcessarParcelaDetectadaAsync(
                        contaCartao, dataVencimentoFatura, parcelaDetectada.Comerciante, item.Categoria,
                        parcelaDetectada.Numero, parcelaDetectada.Total, item.Valor);
                }
                catch (Exception)
                {
                    continue; // isola — uma linha com dado estranho nunca derruba a varredura inteira.
                }

                item.ParcelamentoId = parcelamento.Id;
                item.NumeroParcela = parcelaDetectada.Numero;
                item.TotalParcelas = parcelaDetectada.Total;
                alterou = true;

                var restantes = parcelaDetectada.Total - parcelaDetectada.Numero;
                resumoPorParcelamento[parcelamento.Id] = new ParcelamentoEncontradoRetroativamenteDto
                {
                    ParcelamentoId = parcelamento.Id,
                    Comerciante = parcelaDetectada.Comerciante,
                    TotalParcelas = parcelaDetectada.Total,
                    MaiorParcelaJaReal = parcelaDetectada.Numero,
                    ParcelasRestantes = restantes,
                    ValorRestante = restantes * item.Valor,
                    DataFinal = dataVencimentoFatura.AddMonths(restantes),
                    Status = parcelamento.Status,
                };
            }

            if (alterou)
            {
                registro.Saidas = new List<ItemFinanceiroSaida>(registro.Saidas);
                registro.SalvoEm = DateTime.UtcNow;
                await _registroRepo.AtualizarAsync(registro);
            }
        }

        var parcelamentos = resumoPorParcelamento.Values.OrderBy(p => p.DataFinal).ToList();
        return new DeteccaoRetroativaParcelamentoResultDto
        {
            ParcelamentosEncontrados = parcelamentos.Count,
            ValorRestanteTotal = parcelamentos.Sum(p => p.ValorRestante),
            DataFinal = parcelamentos.Count > 0 ? parcelamentos.Max(p => p.DataFinal) : null,
            Parcelamentos = parcelamentos,
        };
    }

    private async Task<List<FaturaCartaoDto>> ListarFaturasInternoAsync(ContaBancaria contaCartao)
    {
        var registros = (await _registroRepo.ListarPorContaAsync(contaCartao.Id)).Where(r => !r.Excluido).ToList();
        var pagamentos = await _pagamentoRepo.ListarPorContaCartaoAsync(contaCartao.Id);
        var faturas = await _faturaRepo.ListarPorContaAsync(contaCartao.Id);
        var semOrigem = new List<PagamentoFatura>();
        foreach (var pagamento in pagamentos)
            if (await SemOrigemAsync(pagamento)) semOrigem.Add(pagamento);

        var resultado = CalcularFaturas(contaCartao, registros, pagamentos.Except(semOrigem).ToList(), faturas, DataLocalHelper.Hoje());
        foreach (var p in semOrigem)
        {
            var fatura = resultado.FirstOrDefault(f => p.FaturaId.HasValue ? f.Id == p.FaturaId : f.Id == null && f.Competencia == p.Competencia);
            fatura?.PagamentosSemOrigem.Add(new PagamentoSemOrigemDto { PagamentoId = p.Id, Data = p.Data, Valor = p.ValorPago });
        }
        return resultado;
    }

    // Extraído de ListarFaturasInternoAsync pra reuso fora deste service (item 4 da rodada "Visão
    // de Futuro": a Projeção precisa das mesmas faturas, sem repetir o cálculo de competência/ciclo
    // nem depender deste service inteiro, que faz checagem de acesso por requisição HTTP).
    //
    // Cartão (Bloco 3/4, Money Vision): agrupa primeiro pela Fatura REAL (ItemFinanceiroSaida.
    // FaturaId) — cada arquivo importado é uma fatura só, nunca mais partida pela competência
    // inferida. Compras sem FaturaId (parcelas lançadas direto no cartão, ainda sem documento real)
    // caem num grupo "virtual" por competência inferida, como antes — é só projeção até a fatura
    // real do banco chegar.
    public static List<FaturaCartaoDto> CalcularFaturas(
        ContaBancaria contaCartao, List<RegistroDiario> registrosDaConta, List<PagamentoFatura> pagamentosDaConta,
        List<Fatura> faturasReaisDaConta, DateOnly hoje)
    {
        var comprasPorFaturaId = new Dictionary<Guid, (decimal Total, int Qtd)>();
        var comprasVirtuaisPorCompetencia = new Dictionary<string, (decimal Total, int Qtd)>();
        // Money Vision ("estorno não abate a fatura"): total = compras − estornos/créditos da fatura.
        var estornosPorFaturaId = registrosDaConta
            .SelectMany(r => r.Entradas.Where(EhEstornoDaFatura))
            .GroupBy(e => e.FaturaId!.Value)
            .ToDictionary(g => g.Key, g => (Total: g.Sum(e => e.Valor), Qtd: g.Count()));

        foreach (var r in registrosDaConta)
        {
            foreach (var s in r.Saidas.Where(s => s.TipoCusto != LancamentoFiltro.TipoPagamentoFatura))
            {
                if (s.FaturaId.HasValue)
                {
                    var atual = comprasPorFaturaId.GetValueOrDefault(s.FaturaId.Value, (Total: 0m, Qtd: 0));
                    comprasPorFaturaId[s.FaturaId.Value] = (atual.Total + s.Valor, atual.Qtd + 1);
                }
                else
                {
                    var competencia = ObterCompetencia(r.Data, contaCartao.DiaFechamento);
                    var atual = comprasVirtuaisPorCompetencia.GetValueOrDefault(competencia, (Total: 0m, Qtd: 0));
                    comprasVirtuaisPorCompetencia[competencia] = (atual.Total + s.Valor, atual.Qtd + 1);
                }
            }
        }

        var pagoPorFaturaId = pagamentosDaConta.Where(p => p.FaturaId.HasValue)
            .GroupBy(p => p.FaturaId!.Value)
            .ToDictionary(g => g.Key, g => g.Sum(p => p.ValorPago));
        var pagoVirtualPorCompetencia = pagamentosDaConta.Where(p => !p.FaturaId.HasValue)
            .GroupBy(p => p.Competencia)
            .ToDictionary(g => g.Key, g => g.Sum(p => p.ValorPago));

        var resultado = new List<FaturaCartaoDto>();

        var idsComMovimento = comprasPorFaturaId.Keys.Union(pagoPorFaturaId.Keys).Union(estornosPorFaturaId.Keys).Distinct();
        foreach (var faturaId in idsComMovimento)
        {
            var fatura = faturasReaisDaConta.FirstOrDefault(f => f.Id == faturaId);
            if (fatura == null) continue; // pagamento órfão (fatura real removida) — não deveria acontecer, mas não quebra a listagem.

            var (compras, qtd) = comprasPorFaturaId.GetValueOrDefault(faturaId, (0m, 0));
            var (estornos, qtdEstornos) = estornosPorFaturaId.GetValueOrDefault(faturaId, (0m, 0));
            var total = Math.Max(0m, compras - estornos);
            var pago = pagoPorFaturaId.GetValueOrDefault(faturaId, 0m);
            // Sem DataFechamento informado, aproxima pelo mês anterior ao vencimento (mesma relação
            // de 1 mês usada em ObterDatasCiclo pro grupo virtual).
            var fechamento = fatura.DataFechamento ?? fatura.DataVencimento.AddMonths(-1);
            resultado.Add(new FaturaCartaoDto
            {
                Id = fatura.Id,
                Banco = fatura.Banco,
                Competencia = fatura.Competencia,
                DataFechamento = fechamento,
                DataVencimento = fatura.DataVencimento,
                ValorTotal = total,
                ValorPago = pago,
                SaldoDevedor = Math.Max(0m, total - pago),
                QuantidadeCompras = qtd,
                QuantidadeEstornos = qtdEstornos,
                ValorEstornos = estornos,
                Status = CalcularStatus(hoje, fechamento, total, pago),
            });
        }

        var competenciasVirtuais = comprasVirtuaisPorCompetencia.Keys.Union(pagoVirtualPorCompetencia.Keys).Distinct();
        foreach (var competencia in competenciasVirtuais)
        {
            var (total, qtd) = comprasVirtuaisPorCompetencia.GetValueOrDefault(competencia, (0m, 0));
            var pago = pagoVirtualPorCompetencia.GetValueOrDefault(competencia, 0m);
            var (fechamento, vencimento) = ObterDatasCiclo(competencia, contaCartao.DiaFechamento, contaCartao.DiaVencimento);
            resultado.Add(new FaturaCartaoDto
            {
                Id = null,
                Banco = null,
                Competencia = competencia,
                DataFechamento = fechamento,
                DataVencimento = vencimento,
                ValorTotal = total,
                ValorPago = pago,
                SaldoDevedor = Math.Max(0m, total - pago),
                QuantidadeCompras = qtd,
                Status = CalcularStatus(hoje, fechamento, total, pago),
            });
        }

        var entradasSoltas = registrosDaConta
            .SelectMany(r => r.Entradas.Where(e => e.TransferenciaId.HasValue && !e.PagamentoFaturaId.HasValue).Select(e => (r.Data, Item: e)))
            .ToList();
        foreach (var f in resultado.Where(f => f.Status is "Fechada" or "Parcial"))
        {
            f.PagamentosExistentes = entradasSoltas
                .Where(e => e.Data >= f.DataFechamento && e.Data <= f.DataVencimento.AddDays(10)
                    && (ValorParecido(e.Item.Valor, f.SaldoDevedor) || ValorParecido(e.Item.Valor, f.ValorTotal)))
                .OrderBy(e => Math.Abs(e.Item.Valor - f.SaldoDevedor))
                .Select(e => new PagamentoExistenteDto { LancamentoId = e.Item.Id, Data = e.Data, Valor = e.Item.Valor, Descricao = e.Item.Descricao })
                .ToList();
        }

        return resultado.OrderByDescending(f => f.DataVencimento).ToList();
    }

    private static bool EhEstornoDaFatura(ItemFinanceiro e) =>
        e.FaturaId.HasValue && !e.TransferenciaId.HasValue && !e.PagamentoFaturaId.HasValue
        && e.TipoCusto != LancamentoFiltro.TipoPagamentoFatura;

    // Money Vision ("pagamento ligado à fatura errada"): o pagamento é da fatura cujo VENCIMENTO
    // está mais perto da data dele (de 5 dias antes a 10 depois) e cujo saldo devedor bate com o
    // valor. Fatura do mesmo banco da conta de origem tem preferência. Empate → não decide.
    public static FaturaCartaoDto? EscolherFaturaDoPagamento(
        IEnumerable<FaturaCartaoDto> faturas, DateOnly data, decimal valor, string? nomeContaOrigem)
    {
        var candidatas = faturas.Where(f => f.Id.HasValue
                && data >= f.DataVencimento.AddDays(-5) && data <= f.DataVencimento.AddDays(10)
                && Math.Abs(f.SaldoDevedor - valor) <= ToleranciaQuitacao)
            .ToList();
        var doMesmoBanco = candidatas.Where(f => MesmoBancoDaConta(f.Banco, nomeContaOrigem)).ToList();
        if (doMesmoBanco.Count > 0) candidatas = doMesmoBanco;

        var ordenadas = candidatas.OrderBy(f => Math.Abs(f.DataVencimento.DayNumber - data.DayNumber)).ToList();
        if (ordenadas.Count == 0) return null;
        if (ordenadas.Count > 1 && Math.Abs(ordenadas[0].DataVencimento.DayNumber - data.DayNumber)
                == Math.Abs(ordenadas[1].DataVencimento.DayNumber - data.DayNumber))
            return null;
        return ordenadas[0];
    }

    private static bool MesmoBancoDaConta(string? banco, string? nomeConta) =>
        !string.IsNullOrWhiteSpace(banco) && !string.IsNullOrWhiteSpace(nomeConta)
        && (nomeConta.Contains(banco.Trim(), StringComparison.OrdinalIgnoreCase)
            || banco.Contains(nomeConta.Trim(), StringComparison.OrdinalIgnoreCase));

    // "Valor parecido": até 5% de diferença (juros, tarifa, arredondamento do banco).
    private static bool ValorParecido(decimal valor, decimal alvo) =>
        alvo > ToleranciaQuitacao && Math.Abs(valor - alvo) <= Math.Max(0.01m, alvo * 0.05m);

    private static string CalcularStatus(DateOnly hoje, DateOnly fechamento, decimal total, decimal pago)
    {
        if (hoje < fechamento) return "Aberta";
        var saldoDevedor = total - pago;
        if (saldoDevedor <= ToleranciaQuitacao) return "Paga";
        return pago > ToleranciaQuitacao ? "Parcial" : "Fechada";
    }

    public record ParcelaFuturaProjetada(string Descricao, decimal Valor, DateOnly DataVencimento);

    // Item 7 (Bloco 5, opcional — Money Vision): compra parcelada identificada pelo PRÓPRIO
    // extrato do banco ("<comerciante> - Parcela N/M", ver ParcelaDescricaoParser) ainda não tem
    // fatura real pras parcelas futuras (M-N meses adiante) — projeta pra Projeção/Meu Futuro
    // mostrarem esse compromisso já esperado, mesmo sem o arquivo do banco daquele mês futuro.
    // Nunca persiste nada: pura leitura, igual a CalcularFaturas — some automaticamente quando a
    // fatura real daquele mês for importada (a parcela real importada passa a ser o "máximo
    // visto" do grupo, encurtando quantas parcelas futuras ainda faltam projetar).
    public static List<ParcelaFuturaProjetada> CalcularParcelasFuturasProjetadas(
        ContaBancaria contaCartao, List<RegistroDiario> registrosDaConta)
    {
        // Agrupa pelo nome do comerciante (extraído da própria descrição) + total de parcelas —
        // guarda a parcela de MAIOR número já importada de verdade (base pra projetar o resto).
        var grupos = new Dictionary<(string Comerciante, int Total), (int MaxNumero, decimal Valor, DateOnly DataMax)>();

        foreach (var r in registrosDaConta.Where(r => !r.Excluido))
        {
            // Com ParcelamentoId, as futuras já existem como previstas em Contas a Pagar (que a
            // Projeção soma) — projetar aqui também contaria a mesma parcela duas vezes.
            foreach (var s in r.Saidas.Where(s => s.NumeroParcela.HasValue && s.TotalParcelas.HasValue && !s.ParcelamentoId.HasValue))
            {
                var parse = ParcelaDescricaoParser.TentarExtrair(s.Descricao);
                if (parse == null) continue; // descrição foi editada manualmente — não dá mais pra confiar no padrão.

                var chave = (parse.Comerciante, parse.Total);
                if (!grupos.TryGetValue(chave, out var atual) || s.NumeroParcela!.Value > atual.MaxNumero)
                    grupos[chave] = (s.NumeroParcela!.Value, s.Valor, r.Data);
            }
        }

        var resultado = new List<ParcelaFuturaProjetada>();
        foreach (var ((comerciante, total), info) in grupos)
        {
            for (var numero = info.MaxNumero + 1; numero <= total; numero++)
            {
                var dataPrevista = info.DataMax.AddMonths(numero - info.MaxNumero);
                var competencia = ObterCompetencia(dataPrevista, contaCartao.DiaFechamento);
                var (_, vencimento) = ObterDatasCiclo(competencia, contaCartao.DiaFechamento, contaCartao.DiaVencimento);
                resultado.Add(new ParcelaFuturaProjetada($"{comerciante} - Parcela {numero}/{total} (previsto)", info.Valor, vencimento));
            }
        }
        return resultado;
    }

    /// <summary>
    /// Em qual fatura (competência "yyyy-MM", identificada pelo mês em que ela FECHA) uma compra
    /// cai, dado o dia de fechamento do cartão. Sem DiaFechamento configurado, cai no mês
    /// calendário da própria compra — aproximação razoável até o usuário preencher o campo.
    /// </summary>
    public static string ObterCompetencia(DateOnly data, int? diaFechamento)
    {
        if (!diaFechamento.HasValue) return $"{data.Year:D4}-{data.Month:D2}";

        var fechamento = Math.Clamp(diaFechamento.Value, 1, 28);
        var mesCompetencia = data.Day <= fechamento
            ? new DateOnly(data.Year, data.Month, 1)
            : new DateOnly(data.Year, data.Month, 1).AddMonths(1);
        return $"{mesCompetencia.Year:D4}-{mesCompetencia.Month:D2}";
    }

    // Vencimento, na prática, cai no mês seguinte ao fechamento — mesmo sem DiaVencimento
    // configurado, usa o próprio dia de fechamento como aproximação.
    private static (DateOnly Fechamento, DateOnly Vencimento) ObterDatasCiclo(
        string competencia, int? diaFechamento, int? diaVencimento)
    {
        var partes = competencia.Split('-');
        var ano = int.Parse(partes[0]);
        var mes = int.Parse(partes[1]);
        var ultimoDiaMes = new DateOnly(ano, mes, 1).AddMonths(1).AddDays(-1);

        var diaFech = Math.Clamp(diaFechamento ?? ultimoDiaMes.Day, 1, ultimoDiaMes.Day);
        var fechamento = new DateOnly(ano, mes, diaFech);

        var mesVencimento = fechamento.AddMonths(1);
        var ultimoDiaMesVencimento = new DateOnly(mesVencimento.Year, mesVencimento.Month, 1).AddMonths(1).AddDays(-1);
        var diaVenc = Math.Clamp(diaVencimento ?? diaFech, 1, ultimoDiaMesVencimento.Day);
        var vencimento = new DateOnly(mesVencimento.Year, mesVencimento.Month, diaVenc);

        return (fechamento, vencimento);
    }

    private async Task<ContaBancaria> ObterCartaoOuFalharAsync(Guid contaCartaoId)
    {
        var conta = await _contaRepo.ObterPorIdAsync(contaCartaoId)
            ?? throw new ApiException(404, CodigoRetorno.REGISTRO_NAO_ENCONTRADO, "Conta bancária não encontrada.");
        if (conta.Tipo != "CartaoCredito")
            throw new ApiException(400, CodigoRetorno.CONTA_NAO_E_CARTAO, "Esta conta não é um cartão de crédito.");
        return conta;
    }

    private static void VerificarAcesso(Guid clienteId, Guid usuarioLogadoId, string perfil)
    {
        if (perfil == "cliente" && usuarioLogadoId != clienteId)
            throw new ApiException(403, CodigoRetorno.ACESSO_NEGADO, "Acesso negado.");
    }

    private static PagamentoFaturaDto MapToDto(PagamentoFatura p, string contaCartaoNome, string contaOrigemNome) => new()
    {
        Id = p.Id,
        ContaCartaoId = p.ContaCartaoId,
        ContaCartaoNome = contaCartaoNome,
        ContaOrigemId = p.ContaOrigemId,
        ContaOrigemNome = contaOrigemNome,
        Competencia = p.Competencia,
        FaturaId = p.FaturaId,
        ValorPago = p.ValorPago,
        Data = p.Data,
        CriadoEm = p.CriadoEm,
    };
}
