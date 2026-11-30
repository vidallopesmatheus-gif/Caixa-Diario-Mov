using CaixaDiario.API.DTOs.Admin;
using CaixaDiario.API.Models;
using CaixaDiario.API.Repositories.Interfaces;

namespace CaixaDiario.API.Services;

// Money Vision: "fatura do C6 dividida em duas + pagamentos não vinculados" (item 3) — migração
// de reparo pra produção. Antes da reutilização de fatura por banco+competência existir
// (ImportacaoService), cada importação criava uma Fatura nova mesmo quando já havia uma pro mesmo
// banco/competência/conta — mescla essas duplicadas numa só e, depois, tenta vincular
// automaticamente um pagamento (transferência) já existente a cada fatura ainda aberta (mesma
// lógica do pós-importação, ver FaturaCartaoService.AutoVincularPagamentoPorTransferenciaAsync).
// Mesmo padrão dry-run-por-padrão das outras migrações: sem confirmar=true, só relatório (o
// auto-vínculo de pagamento só é tentado quando confirmar=true, por não ter uma versão "preview").
public class CorrigirFaturasService : ICorrigirFaturasService
{
    private readonly IContaBancariaRepository _contaRepo;
    private readonly IRegistroRepository _registroRepo;
    private readonly IFaturaRepository _faturaRepo;
    private readonly IPagamentoFaturaRepository _pagamentoRepo;
    private readonly IFaturaCartaoService _faturaCartaoService;
    private readonly ITransacaoImportadaRepository? _importRepo;

    public CorrigirFaturasService(
        IContaBancariaRepository contaRepo, IRegistroRepository registroRepo, IFaturaRepository faturaRepo,
        IPagamentoFaturaRepository pagamentoRepo, IFaturaCartaoService faturaCartaoService,
        ITransacaoImportadaRepository? importRepo = null)
    {
        _importRepo = importRepo;
        _contaRepo = contaRepo;
        _registroRepo = registroRepo;
        _faturaRepo = faturaRepo;
        _pagamentoRepo = pagamentoRepo;
        _faturaCartaoService = faturaCartaoService;
    }

    public async Task<CorrigirFaturasResultDto> CorrigirAsync(bool confirmar)
    {
        var resultado = new CorrigirFaturasResultDto { Confirmado = confirmar };
        var contasCartao = (await _contaRepo.ListarTodasAsync()).Where(c => c.Tipo == "CartaoCredito").ToList();

        // Money Vision ("estorno não abate a fatura"): estorno importado antes de existir o vínculo
        // vai pra fatura das compras importadas junto com ele.
        foreach (var conta in contasCartao)
            resultado.EstornosAtribuidos.AddRange(await AtribuirEstornosAsync(conta, confirmar));

        // Money Vision ("Pagar fatura criou entrada no cartão sem saída"): pagamento que entrou no
        // cartão sem sair de conta nenhuma — reata se a saída está solta numa conta; senão, fica pro
        // usuário dizer de onde saiu (nunca apaga sozinho).
        foreach (var conta in contasCartao)
        {
            foreach (var pagamento in await _faturaCartaoService.ListarPagamentosSemOrigemAsync(conta.Id))
            {
                var origem = await _contaRepo.ObterPorIdAsync(pagamento.ContaOrigemId);
                var item = new PagamentoSemOrigemCorrigidoDto
                {
                    ClienteId = pagamento.ClienteId, ContaCartaoId = conta.Id, PagamentoId = pagamento.Id,
                    Data = pagamento.Data, Valor = pagamento.ValorPago, Competencia = pagamento.Competencia,
                    ContaOrigemId = pagamento.ContaOrigemId, ContaOrigem = origem?.Nome ?? "(conta não existe mais)",
                };
                if (confirmar)
                    item.Acao = await _faturaCartaoService.RepararPagamentoSemOrigemAsync(pagamento)
                        ? "Reatado" : "Sem origem — informe de onde saiu na tela de faturas";
                resultado.PagamentosSemOrigem.Add(item);
            }
        }

        foreach (var conta in contasCartao)
        {
            var faturas = await _faturaRepo.ListarPorContaAsync(conta.Id);

            foreach (var lista in GruposDaMesmaFatura(faturas))
            {
                // Mantém a mais antiga (a que o usuário via primeiro) — as outras são as
                // "sobressalentes" criadas por reimportações antes da reutilização existir.
                var manter = lista[0];

                foreach (var duplicada in lista.Skip(1))
                {
                    resultado.Mesclagens.Add(new FaturaMescladaDto
                    {
                        ClienteId = conta.ClienteId, ContaBancariaId = conta.Id, Banco = manter.Banco,
                        Competencia = manter.Competencia, FaturaMantidaId = manter.Id, FaturaRemovidaId = duplicada.Id,
                    });

                    if (!confirmar) continue;

                    var registros = await _registroRepo.ListarPorContaAsync(conta.Id);
                    foreach (var registro in registros.Where(r => r.Saidas.Any(s => s.FaturaId == duplicada.Id)))
                    {
                        foreach (var item in registro.Saidas.Where(s => s.FaturaId == duplicada.Id))
                            item.FaturaId = manter.Id;
                        registro.Saidas = new List<ItemFinanceiroSaida>(registro.Saidas);
                        registro.SalvoEm = DateTime.UtcNow;
                        await _registroRepo.AtualizarAsync(registro);
                    }

                    var pagamentos = await _pagamentoRepo.ListarPorContaCartaoAsync(conta.Id);
                    foreach (var pagamento in pagamentos.Where(p => p.FaturaId == duplicada.Id))
                    {
                        pagamento.FaturaId = manter.Id;
                        await _pagamentoRepo.AtualizarAsync(pagamento);
                    }

                    await _faturaRepo.RemoverAsync(duplicada);
                }
            }
        }
        resultado.FaturasMescladas = resultado.Mesclagens.Count;

        // Pagamento numa fatura de outro ciclo (ex.: 05/11 na que venceu em 28/09) vai pra certa.
        foreach (var conta in contasCartao)
            foreach (var (pagamento, de, para) in await _faturaCartaoService.ReapontarPagamentosAsync(conta.Id, confirmar))
                resultado.PagamentosReapontados.Add(new PagamentoReapontadoDto
                {
                    ClienteId = pagamento.ClienteId, PagamentoId = pagamento.Id, Data = pagamento.Data,
                    Valor = pagamento.ValorPago, De = de, Para = para,
                });

        if (!confirmar) return resultado;

        // Só no fim: cada transferência pro cartão ainda solta vai pra fatura que a regra do
        // vencimento escolher (nunca cria lançamento, ambíguo fica como está).
        foreach (var conta in contasCartao)
            resultado.PagamentosVinculados += (await _faturaCartaoService.AutoVincularPagamentosAsync(conta.Id)).Count;

        return resultado;
    }

    // Lote de importação = linhas da auditoria gravadas com menos de 2 minutos entre si. A fatura
    // do lote é a das compras dele; o estorno solto do mesmo lote vai pra ela.
    private async Task<List<EstornoAtribuidoDto>> AtribuirEstornosAsync(ContaBancaria conta, bool confirmar)
    {
        var atribuidos = new List<EstornoAtribuidoDto>();
        if (_importRepo == null) return atribuidos;
        var registros = (await _registroRepo.ListarPorContaAsync(conta.Id)).Where(r => !r.Excluido).ToList();
        var soltos = registros.SelectMany(r => r.Entradas.Where(e => !e.FaturaId.HasValue && !e.TransferenciaId.HasValue
                && !e.PagamentoFaturaId.HasValue && e.TipoCusto != LancamentoFiltro.TipoPagamentoFatura
                && !LancamentoFiltro.PareceRecebimentoDePagamento(e.Descricao)).Select(e => (Registro: r, Item: e)))
            .ToList();
        if (soltos.Count == 0) return atribuidos;

        var lotes = new List<List<TransacaoImportada>>();
        foreach (var linha in (await _importRepo.ListarPorContaAsync(conta.Id)).Where(t => t.Status != "Ignorada").OrderBy(t => t.ImportadoEm))
        {
            if (lotes.Count == 0 || (linha.ImportadoEm - lotes[^1][^1].ImportadoEm).TotalMinutes > 2) lotes.Add(new());
            lotes[^1].Add(linha);
        }

        var tocados = new HashSet<RegistroDiario>();
        foreach (var lote in lotes)
        {
            var faturaDoLote = lote.Where(l => l.Tipo == "Saida")
                .SelectMany(l => registros.SelectMany(r => r.Saidas.Where(sd => sd.FaturaId.HasValue && MesmaLinha(l, sd.DataCompraOriginal ?? r.Data, r.Data, sd.Valor, sd.Descricao))))
                .GroupBy(sd => sd.FaturaId!.Value).OrderByDescending(g => g.Count()).Select(g => (Guid?)g.Key).FirstOrDefault();
            if (faturaDoLote == null) continue;

            foreach (var linha in lote.Where(l => l.Tipo == "Entrada"))
            {
                var solto = soltos.FirstOrDefault(x => !x.Item.FaturaId.HasValue && MesmaLinha(linha, x.Registro.Data, x.Registro.Data, x.Item.Valor, x.Item.Descricao));
                if (solto.Item == null) continue;
                atribuidos.Add(new EstornoAtribuidoDto
                {
                    ClienteId = conta.ClienteId, ContaCartaoId = conta.Id, Data = solto.Registro.Data,
                    Descricao = solto.Item.Descricao, Valor = solto.Item.Valor, FaturaId = faturaDoLote.Value,
                });
                solto.Item.FaturaId = faturaDoLote; // marca mesmo no relatório, pra não atribuir duas vezes
                tocados.Add(solto.Registro);
            }
        }

        if (confirmar)
            foreach (var registro in tocados)
            {
                registro.Entradas = new List<ItemFinanceiro>(registro.Entradas);
                registro.SalvoEm = DateTime.UtcNow;
                await _registroRepo.AtualizarAsync(registro);
            }
        return atribuidos;
    }

    private static bool MesmaLinha(TransacaoImportada linha, DateOnly dataArquivo, DateOnly dataGravada, decimal valor, string descricao) =>
        (linha.Data == dataArquivo || linha.Data == dataGravada) && Math.Abs(Math.Abs(linha.Valor) - valor) < 0.01m
        && string.Equals(linha.Descricao.Trim(), descricao.Trim(), StringComparison.OrdinalIgnoreCase);

    // Mesmo banco e mesma competência — ou mesmo mês de vencimento (competência editada à mão ou
    // sugerida diferente em cada importação parte a mesma fatura do banco em duas).
    private static List<List<Fatura>> GruposDaMesmaFatura(List<Fatura> faturas)
    {
        var grupos = new List<List<Fatura>>();
        foreach (var f in faturas.OrderBy(f => f.CriadoEm))
        {
            var grupo = grupos.FirstOrDefault(g => g.Any(o =>
                string.Equals(o.Banco.Trim(), f.Banco.Trim(), StringComparison.OrdinalIgnoreCase)
                && (o.Competencia == f.Competencia
                    || (o.DataVencimento.Year, o.DataVencimento.Month) == (f.DataVencimento.Year, f.DataVencimento.Month))));
            if (grupo != null) grupo.Add(f);
            else grupos.Add(new List<Fatura> { f });
        }
        return grupos.Where(g => g.Count > 1).ToList();
    }
}
