using System.Text.Json;
using CaixaDiario.API.DTOs.Registros;
using CaixaDiario.API.Enums;
using CaixaDiario.API.Exceptions;
using CaixaDiario.API.Models;
using CaixaDiario.API.Repositories.Interfaces;

namespace CaixaDiario.API.Services;

public class RegistroService : IRegistroService
{
    private readonly IRegistroRepository _registroRepository;
    private readonly IAuditService _auditService;
    private readonly IRecorrenciaService _recorrenciaService;
    private readonly IContaBancariaRepository _contaBancariaRepository;
    private readonly IConciliacaoService _conciliacaoService;
    private readonly ICategoriaRepository _categoriaRepository;

    public RegistroService(
        IRegistroRepository registroRepository,
        IAuditService auditService,
        IRecorrenciaService recorrenciaService,
        IContaBancariaRepository contaBancariaRepository,
        IConciliacaoService conciliacaoService,
        ICategoriaRepository categoriaRepository)
    {
        _registroRepository = registroRepository;
        _auditService = auditService;
        _recorrenciaService = recorrenciaService;
        _contaBancariaRepository = contaBancariaRepository;
        _conciliacaoService = conciliacaoService;
        _categoriaRepository = categoriaRepository;
    }

    public async Task<List<RegistroDto>> ListarPorClienteAsync(Guid clienteId, Guid usuarioLogadoId, string perfil)
    {
        if (perfil == "cliente" && usuarioLogadoId != clienteId)
            throw new ApiException(403, CodigoRetorno.ACESSO_NEGADO, "Acesso negado.");

        // Parte 2 (integridade de dados): nenhum GET pode criar/alterar dados — a materialização
        // de ocorrências recorrentes agora só acontece na criação/edição da recorrente
        // (ContaRecorrenteService) e no job diário (MaterializacaoRecorrenciaJob).
        var registros = await _registroRepository.ListarPorClienteAsync(clienteId);
        return registros.Select(MapToDto).ToList();
    }

    public async Task<RegistroDto> ObterPorDataAsync(Guid clienteId, DateOnly data, Guid usuarioLogadoId, string perfil, Guid? contaBancariaId = null)
    {
        if (perfil == "cliente" && usuarioLogadoId != clienteId)
            throw new ApiException(403, CodigoRetorno.ACESSO_NEGADO, "Acesso negado.");

        var contas = await _contaBancariaRepository.ListarPorClienteAsync(clienteId);
        var contaId = ResolverContaPadrao(contas, contaBancariaId);
        // [CRÍTICO, 4ª vez] Só cai pro "qualquer conta, mesma data" quando o CHAMADOR não pediu
        // uma conta específica (registro legado sem conta vinculada). Quando uma conta EXATA foi
        // pedida (ex.: tela de Caixa perguntando "a conta X já tem algo hoje?" antes de mesclar um
        // item novo), null aqui significa só "essa conta ainda não tem registro nesse dia" — cair
        // pro registro de OUTRA conta na mesma data já causou a mistura de itens/saldo entre contas.
        var registro = await _registroRepository.ObterPorContaEDataAsync(contaId, data);
        if (registro == null && !contaBancariaId.HasValue)
            registro = await _registroRepository.ObterPorClienteEDataAsync(clienteId, data);

        if (registro != null) return MapToDto(registro);

        // Fase 1.13: não ter lançado nada ainda num dia não é um erro — devolve um registro
        // "vazio" (200), com o saldo inicial já calculado a partir do último registro anterior
        // desta mesma conta (ou o SaldoInicial da conta, se não houver nenhum). Isso tira do
        // frontend a obrigação de tratar 404 como "controle de fluxo normal".
        var anterior = (await _registroRepository.ListarPorContaAsync(contaId))
            .Where(r => !r.Excluido && r.Data < data)
            .OrderByDescending(r => r.Data)
            .FirstOrDefault();
        var saldoBase = anterior?.SaldoFinal ?? contas.FirstOrDefault(c => c.Id == contaId)?.SaldoInicial ?? 0m;

        return new RegistroDto
        {
            Id = Guid.Empty, ClienteId = clienteId, ContaBancariaId = contaId, Data = data,
            Inicio = saldoBase, Entradas = new(), Saidas = new(), ContasReceber = new(), ContasPagar = new(),
            SaldoFinal = saldoBase, SalvoEm = DateTime.MinValue,
        };
    }

    public async Task<(RegistroDto dto, bool criado)> SalvarAsync(CriarRegistroDto dto, string nomeUsuarioLogado)
    {
        if (dto.Saidas.Any(s => string.IsNullOrWhiteSpace(s.Categoria)))
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Toda saída deve ter uma categoria.", "categoria");

        var contas = await _contaBancariaRepository.ListarPorClienteAsync(dto.ClienteId);

        // Cada item de ContasReceber/ContasPagar pode trazer sua própria ContaBancariaId (ex.: modal
        // "Confirmar recebimento" escolhendo uma conta diferente da conta padrão do registro) — sem essa
        // checagem, um payload adulterado conseguia gravar baixa numa conta de outro cliente ou inativa.
        foreach (var item in dto.ContasReceber.Concat(dto.ContasPagar))
            ValidarContaVinculada(contas, item.ContaBancariaId);

        // Id explícito é a forma mais segura de apontar pra UM registro específico — não depende de
        // (ClienteId, Data, ContaBancariaId) baterem exatamente. Quando vem preenchido, é autoritativo:
        // não cai pra busca por data/conta nem silenciosamente ignora um Id que não existe mais.
        RegistroDiario? existente;
        if (dto.Id.HasValue)
        {
            existente = await _registroRepository.ObterPorIdAsync(dto.Id.Value)
                ?? throw new ApiException(404, CodigoRetorno.REGISTRO_NAO_ENCONTRADO, "Registro não encontrado.");
            if (existente.ClienteId != dto.ClienteId)
                throw new ApiException(403, CodigoRetorno.ACESSO_NEGADO, "Acesso negado.");
            // A cascata de recálculo dos dias seguintes (RecalcularDiasSeguintesAsync) usa dto.Data —
            // se divergisse da data real do registro encontrado, recalcularia a partir do dia errado.
            if (existente.Data != dto.Data)
                throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Data não corresponde ao registro informado.", "data");
        }
        else
        {
            // Localiza o registro já existente pela conta EXATA informada (inclusive ausente) — nunca
            // resolvendo pra uma "conta padrão" aqui. Um registro sem conta vinculada (ex.: ocorrência
            // de recorrência materializada sem ContaBancariaId) é um registro DIFERENTE do registro da
            // conta padrão naquele mesmo dia; resolver a conta antes de buscar fazia a edição de um
            // mirar (e sobrescrever) o registro errado sempre que ContaBancariaId vinha null.
            existente = dto.ContaBancariaId.HasValue
                ? await _registroRepository.ObterPorContaEDataAsync(dto.ContaBancariaId.Value, dto.Data)
                : await _registroRepository.ObterPorClienteEDataSemContaAsync(dto.ClienteId, dto.Data);
        }

        // Só resolve pra uma conta padrão quando precisamos de ALGUMA conta concreta: pra criar um
        // registro novo, ou pra atribuir aos itens de ContasReceber/ContasPagar que não trazem a
        // própria conta. Preservar o ContaBancariaId do registro já existente, quando há um.
        var contaId = existente?.ContaBancariaId ?? ResolverContaPadrao(contas, dto.ContaBancariaId);

        // Só bloqueia data futura pra registro NOVO — um lançamento manual de Caixa num dia que
        // ainda não aconteceu. Um registro já EXISTENTE pode legitimamente ter Data futura:
        // RecorrenciaService materializa contas a pagar/receber com antecedência pro mês inteiro
        // (ver MaterializarMesAtualAsync). Resalvar esse registro — baixa, edição ou exclusão de
        // uma pendência — não é "lançar no futuro", é continuar algo que já existe; barrar isso
        // impedia até confirmar recebimento antecipado de uma conta com vencimento amanhã.
        if (existente == null && dto.Data > DataLocalHelper.Hoje())
            throw new ApiException(400, CodigoRetorno.DATA_FUTURA, "Não é possível registrar data futura.", "data");

        var registrosCliente = (await _registroRepository.ListarPorClienteAsync(dto.ClienteId)) ?? new List<RegistroDiario>();
        // Money Vision ("toda vez preciso lançar ajuste"): nunca o Inicio que o navegador mandou (o
        // Caixa calcula o dele a partir do que tinha carregado, que podia estar desatualizado) —
        // é sempre o saldo final do dia anterior desta conta. Só registro legado sem conta
        // vinculada (fora de qualquer cadeia) continua usando o informado.
        var foraDaCadeia = existente != null && !existente.ContaBancariaId.HasValue;
        var inicio = foraDaCadeia
            ? dto.Inicio
            : registrosCliente
                .Where(r => r.ContaBancariaId == contaId && !r.Excluido && r.Data < dto.Data)
                .OrderByDescending(r => r.Data)
                .FirstOrDefault()?.SaldoFinal
              ?? contas.FirstOrDefault(c => c.Id == contaId)?.SaldoInicial ?? dto.Inicio;
        var dadosAntes = existente != null ? JsonSerializer.Serialize(MapToDto(existente)) : null;
        var referenciasReceber = registrosCliente
            .Where(r => r.Id != existente?.Id && r.Data != dto.Data)
            .SelectMany(r => r.ContasReceber)
            .ToList();
        var referenciasPagar = registrosCliente
            .Where(r => r.Id != existente?.Id && r.Data != dto.Data)
            .SelectMany(r => r.ContasPagar)
            .ToList();

        var contasReceberEntrada = FiltrarDuplicadas(dto.ContasReceber.Select(d => MapContaDto(d, contaId)).ToList(), referenciasReceber);
        var contasPagarEntrada = FiltrarDuplicadas(dto.ContasPagar.Select(d => MapContaDto(d, contaId)).ToList(), referenciasPagar);

        if (existente != null)
        {
            var contasReceberAntes = existente.ContasReceber;
            var contasPagarAntes = existente.ContasPagar;

            existente.Inicio = inicio;
            existente.Entradas = PreservarVinculos(existente.Entradas, DeduplicarPorId(dto.Entradas.Select(MapItemDto).ToList(), e => e.Id));
            existente.Saidas = PreservarVinculos(existente.Saidas, DeduplicarPorId(dto.Saidas.Select(MapSaidaDto).ToList(), s => s.Id));
            existente.ContasReceber = AplicarBaixaAutomatica(MesclarContas(contasReceberAntes, contasReceberEntrada), dto.Data);
            existente.ContasPagar = AplicarBaixaAutomatica(MesclarContas(contasPagarAntes, contasPagarEntrada), dto.Data);
            DesmarcarDuplicatas(existente.ContasReceber, referenciasReceber);
            DesmarcarDuplicatas(existente.ContasPagar, referenciasPagar);

            // Só pelos efeitos colaterais (DataBaixa/ValorRealizado de cada título) — o saldo do dia
            // sai de SaldoEncadeamento, que conta TODAS as baixas sem lançamento do dia, não só as
            // que mudaram neste save (o delta sozinho perdia as baixas já feitas antes).
            _ = AplicarBaixaFinanceira(contasReceberAntes, existente.ContasReceber, dto.Data, isReceber: true)
                       + AplicarBaixaFinanceira(contasPagarAntes, existente.ContasPagar, dto.Data, isReceber: false);
            existente.SaldoFinal = inicio + SaldoEncadeamento.EfeitoDoDia(existente);
            existente.SalvoEm = DateTime.UtcNow;
            existente.AtualizadoEm = DateTime.UtcNow;
            existente.UsuarioAtualizacao = nomeUsuarioLogado;

            // Antes de persistir: alguma ocorrência de recorrência que estava aqui e sumiu da
            // lista final foi excluída pelo cliente — registra a dispensa, senão a próxima
            // materialização (toda vez que a lista é recarregada) recria ela na hora.
            var removidas = OcorrenciasRecorrentesRemovidas(contasReceberAntes, existente.ContasReceber)
                .Concat(OcorrenciasRecorrentesRemovidas(contasPagarAntes, existente.ContasPagar));
            foreach (var (recorrenciaId, dataVencimento) in removidas)
                await _recorrenciaService.DispensarOcorrenciaAsync(existente.ClienteId, recorrenciaId, dataVencimento);

            var atualizado = await _registroRepository.AtualizarAsync(existente);
            var resultDto = MapToDto(atualizado);

            await _auditService.LogAsync(existente.ClienteId, Guid.Empty, "RegistroDiario", "Edicao",
                $"{existente.ClienteId}/{existente.Data}", dadosAntes, JsonSerializer.Serialize(resultDto));

            await RecalcularDiasSeguintesAsync(_registroRepository, contaId, dto.Data, atualizado.SaldoFinal, registrosCliente);
            resultDto.TotalSugestoesVinculo = await CalcularTotalSugestoesVinculoAsync(existente.ClienteId, dto.Data, contaId);

            return (resultDto, false);
        }

        var contasReceberNovo = AplicarBaixaAutomatica(MesclarContas(new List<ContaProvisionada>(), contasReceberEntrada), dto.Data);
        var contasPagarNovo = AplicarBaixaAutomatica(MesclarContas(new List<ContaProvisionada>(), contasPagarEntrada), dto.Data);
        DesmarcarDuplicatas(contasReceberNovo, referenciasReceber);
        DesmarcarDuplicatas(contasPagarNovo, referenciasPagar);

        _ = AplicarBaixaFinanceira(new List<ContaProvisionada>(), contasReceberNovo, dto.Data, isReceber: true)
                       + AplicarBaixaFinanceira(new List<ContaProvisionada>(), contasPagarNovo, dto.Data, isReceber: false);

        var entradasNovo = DeduplicarPorId(dto.Entradas.Select(MapItemDto).ToList(), e => e.Id);
        var saidasNovo = DeduplicarPorId(dto.Saidas.Select(MapSaidaDto).ToList(), s => s.Id);

        var novo = new RegistroDiario
        {
            Id = Guid.NewGuid(),
            ClienteId = dto.ClienteId,
            ContaBancariaId = contaId,
            Data = dto.Data,
            Inicio = inicio,
            Entradas = entradasNovo,
            Saidas = saidasNovo,
            ContasReceber = contasReceberNovo,
            ContasPagar = contasPagarNovo,
            SaldoFinal = inicio,
            CriadoEm = DateTime.UtcNow,
            SalvoEm = DateTime.UtcNow,
            UsuarioAtualizacao = nomeUsuarioLogado
        };
        novo.SaldoFinal = inicio + SaldoEncadeamento.EfeitoDoDia(novo);

        var criado = await _registroRepository.AdicionarAsync(novo);
        var criadoDto = MapToDto(criado);

        await _auditService.LogAsync(novo.ClienteId, Guid.Empty, "RegistroDiario", "Criacao",
            $"{novo.ClienteId}/{novo.Data}", null, JsonSerializer.Serialize(criadoDto));

        await RecalcularDiasSeguintesAsync(_registroRepository, contaId, dto.Data, criado.SaldoFinal, registrosCliente);
        criadoDto.TotalSugestoesVinculo = await CalcularTotalSugestoesVinculoAsync(novo.ClienteId, dto.Data, contaId);

        return (criadoDto, true);
    }

    // Item 3.3: o motor de vínculo roda depois de salvar o Caixa (igual já rodava depois de
    // importar) — a tela avisa "X contas previstas encontradas" sem o usuário precisar ir a
    // Contas só pra descobrir que o pagamento que ele acabou de lançar já tinha um título pendente
    // esperando. Nunca falha o salvamento (já persistido) por causa disso — só não avisa.
    private async Task<int> CalcularTotalSugestoesVinculoAsync(Guid clienteId, DateOnly data, Guid contaBancariaId)
    {
        try
        {
            var sugestoes = await _conciliacaoService.ListarSugestoesAsync(
                clienteId, data, data, clienteId, "cliente", contaBancariaId);
            return sugestoes.Count;
        }
        catch (ApiException)
        {
            return 0;
        }
    }

    // Nunca confia no "SaldoFinal" que o cliente mandou (na prática o valor digitado em "Confirmar
    // saldo", só pra conferência visual) — o saldo gravado é sempre a matemática real do dia, senão
    // um valor digitado errado (de propósito ou não) corrompe o livro-caixa. Arredonda em decimal
    // (nunca double) pra bater centavo a centavo com o que a tela mostra.
    // internal: também usado por ContaProvisionadaService (Fase 0.4/0.5) — nunca duplicar essa
    // conta em outro lugar.
    internal static decimal CalcularSaldoFinal(decimal inicio, List<ItemFinanceiro> entradas, List<ItemFinanceiroSaida> saidas, decimal ajuste)
    {
        var calculado = inicio + entradas.Sum(e => e.Valor) - saidas.Sum(s => s.Valor);
        return Math.Round(calculado, 2, MidpointRounding.AwayFromZero) + ajuste;
    }

    // Quando um dia muda, todo dia seguinte da MESMA conta (inclusive futuros já materializados, ex.:
    // recorrências) precisa partir do novo saldo. Recalcula o próprio dia (se ele está na lista) e
    // TODOS os seguintes pela função única (SaldoEncadeamento) — sem early-exit: parar no primeiro
    // dia "já consistente" assumia que os de depois também estavam, e uma cadeia corrompida no meio
    // nunca era alcançada. O saldo final do dia anterior a `data` é a âncora (já certo, porque toda
    // escrita anterior também recalculou dali em diante); sem o dia na lista (ex.: acabou de ser
    // excluído, ou é novo e ainda não estava no snapshot), a âncora é o saldoFinalDoDia informado.
    // internal static (recebe o repositório por parâmetro): também usado por ContaProvisionadaService.
    internal static async Task RecalcularDiasSeguintesAsync(
        IRegistroRepository registroRepository, Guid contaId, DateOnly data, decimal saldoFinalDoDia, List<RegistroDiario> registrosCliente)
    {
        var daConta = registrosCliente.Where(r => r.ContaBancariaId == contaId && !r.Excluido).OrderBy(r => r.Data).ToList();
        var doDia = daConta.FirstOrDefault(r => r.Data == data);
        var anterior = daConta.LastOrDefault(r => r.Data < data);
        var alterados = doDia != null
            ? SaldoEncadeamento.Encadear(anterior?.SaldoFinal ?? doDia.Inicio, daConta.Where(r => r.Data >= data))
            : SaldoEncadeamento.Encadear(saldoFinalDoDia, daConta.Where(r => r.Data > data));
        foreach (var registro in alterados) await registroRepository.AtualizarAsync(registro);
    }

    // Money Vision: "saldo não fecha com o extrato" — reencadeia a conta INTEIRA desde o saldo
    // inicial pela função única (SaldoEncadeamento): Inicio = saldo final do dia anterior e SaldoFinal
    // = Inicio + efeito real do dia (entradas, saídas e baixas sem lançamento), nunca o "SaldoFinal −
    // Inicio" que estava gravado — esse delta guardado era justamente o que um write path errado
    // corrompia. Idempotente: é o que os write paths e a migração de reparo em produção chamam.
    internal static async Task RecalcularContaInteiraAsync(
        IRegistroRepository registroRepository, Guid contaId, decimal saldoInicialDaConta, List<RegistroDiario>? registrosCliente = null)
    {
        var registros = (registrosCliente ?? await registroRepository.ListarPorContaAsync(contaId))
            .Where(r => r.ContaBancariaId == contaId && !r.Excluido);
        foreach (var registro in SaldoEncadeamento.Encadear(saldoInicialDaConta, registros))
            await registroRepository.AtualizarAsync(registro);
    }

    public async Task ExcluirAsync(Guid clienteId, DateOnly data, Guid? contaBancariaId, string motivo, Guid usuarioLogadoId, string perfil)
    {
        if (perfil == "cliente" && usuarioLogadoId != clienteId)
            throw new ApiException(403, CodigoRetorno.ACESSO_NEGADO, "Acesso negado.");

        if (string.IsNullOrWhiteSpace(motivo))
            throw new ApiException(400, CodigoRetorno.MOTIVO_OBRIGATORIO, "Motivo de exclusão é obrigatório.", "motivo_exclusao");

        var contas = await _contaBancariaRepository.ListarPorClienteAsync(clienteId);
        ValidarContaVinculada(contas, contaBancariaId);

        // Localiza pela conta EXATA informada (inclusive ausente) — nunca resolvendo pra uma "conta
        // padrão". Com mais de uma conta tendo registro no mesmo dia, resolver pra uma conta padrão
        // sempre apagava o registro dela (ou o primeiro encontrado), mesmo quando o usuário queria
        // excluir o de outra conta.
        var registro = (contaBancariaId.HasValue
                ? await _registroRepository.ObterPorContaEDataAsync(contaBancariaId.Value, data)
                : await _registroRepository.ObterPorClienteEDataSemContaAsync(clienteId, data))
            ?? throw new ApiException(404, CodigoRetorno.REGISTRO_NAO_ENCONTRADO, "Registro não encontrado.");

        var dadosAntes = JsonSerializer.Serialize(MapToDto(registro));
        registro.Excluido = true;
        registro.MotivoExclusao = motivo;
        registro.AtualizadoEm = DateTime.UtcNow;
        registro.UsuarioAtualizacao = usuarioLogadoId.ToString();

        await _registroRepository.AtualizarAsync(registro);

        // Item 2: excluir um dia não pode deixar os dias seguintes da MESMA conta com um Inicio
        // baseado num SaldoFinal que não existe mais — recalcula a cadeia a partir do saldo que
        // passa a valer no lugar do dia excluído (o último registro ativo anterior, ou o saldo
        // inicial da conta, se não houver nenhum). Vale também pra datas futuras (ex.: contas a
        // pagar/receber já materializadas com antecedência) — RecalcularDiasSeguintesAsync não
        // distingue passado de futuro, só segue a cadeia por data. Registro sem conta vinculada
        // nunca participa dessa cadeia (não há "conta" pra recalcular).
        if (registro.ContaBancariaId.HasValue)
        {
            var contaId = registro.ContaBancariaId.Value;
            var anterior = ((await _registroRepository.ListarPorContaAsync(contaId)) ?? new List<RegistroDiario>())
                .Where(r => r.Data < data)
                .OrderByDescending(r => r.Data)
                .FirstOrDefault();
            var saldoBase = anterior?.SaldoFinal ?? contas.FirstOrDefault(c => c.Id == contaId)?.SaldoInicial ?? 0m;

            var registrosCliente = (await _registroRepository.ListarPorClienteAsync(clienteId)) ?? new List<RegistroDiario>();
            await RecalcularDiasSeguintesAsync(_registroRepository, contaId, data, saldoBase, registrosCliente);
        }

        await _auditService.LogAsync(clienteId, usuarioLogadoId, "RegistroDiario", "Exclusao",
            $"{clienteId}/{data}", dadosAntes, null);
    }

    // Item E2 do bundle D6JWEAJa: reclassificar um lançamento a partir do drill-down da DRE —
    // diferente de ImportacaoService.AtualizarCategoriasAsync (que só atende itens ainda
    // "pendentes" de UMA conta), este edita qualquer lançamento já classificado ou não, de
    // qualquer conta do cliente, e grava auditoria (quem/quando/de→para).
    public async Task<EditarCategoriaLancamentoResultDto> EditarCategoriaLancamentoAsync(
        Guid clienteId, Guid usuarioLogadoId, string perfil, EditarCategoriaLancamentoDto dto)
    {
        if (perfil == "cliente" && usuarioLogadoId != clienteId)
            throw new ApiException(403, CodigoRetorno.ACESSO_NEGADO, "Acesso negado.");
        if (string.IsNullOrWhiteSpace(dto.CategoriaNova))
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Informe a categoria.", "categoriaNova");
        if (dto.Tipo is not ("Entrada" or "Saida"))
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Tipo inválido.", "tipo");

        var conta = await _contaBancariaRepository.ObterPorIdAsync(dto.ContaBancariaId)
            ?? throw new ApiException(404, CodigoRetorno.REGISTRO_NAO_ENCONTRADO, "Conta bancária não encontrada.");
        if (conta.ClienteId != clienteId)
            throw new ApiException(403, CodigoRetorno.ACESSO_NEGADO, "Conta bancária não pertence a este cliente.");

        var registro = await _registroRepository.ObterPorContaEDataAsync(dto.ContaBancariaId, dto.Data)
            ?? throw new ApiException(404, CodigoRetorno.REGISTRO_NAO_ENCONTRADO, "Registro não encontrado.");

        var tipoCustoNovo = (await _categoriaRepository.ObterPorNomeAsync(clienteId, dto.CategoriaNova))?.Tipo;
        string? categoriaAnterior;
        string descricaoAlvo;

        if (dto.Tipo == "Entrada")
        {
            var item = registro.Entradas.FirstOrDefault(e => e.Id == dto.LancamentoId)
                ?? throw new ApiException(404, CodigoRetorno.REGISTRO_NAO_ENCONTRADO, "Lançamento não encontrado.");
            GarantirQueNaoEAjuste(item.TipoCusto);
            categoriaAnterior = item.Categoria;
            descricaoAlvo = item.Descricao;
            item.Categoria = dto.CategoriaNova;
            item.TipoCusto = tipoCustoNovo;
            item.PendenteCategorizacao = false;
            item.CategoriaSugerida = false;
            registro.Entradas = new List<ItemFinanceiro>(registro.Entradas);
        }
        else
        {
            var item = registro.Saidas.FirstOrDefault(s => s.Id == dto.LancamentoId)
                ?? throw new ApiException(404, CodigoRetorno.REGISTRO_NAO_ENCONTRADO, "Lançamento não encontrado.");
            GarantirQueNaoEAjuste(item.TipoCusto);
            categoriaAnterior = item.Categoria;
            descricaoAlvo = item.Descricao;
            item.Categoria = dto.CategoriaNova;
            item.TipoCusto = tipoCustoNovo;
            item.PendenteCategorizacao = false;
            item.CategoriaSugerida = false;
            registro.Saidas = new List<ItemFinanceiroSaida>(registro.Saidas);
        }

        registro.SalvoEm = DateTime.UtcNow;
        registro.AtualizadoEm = DateTime.UtcNow;
        await _registroRepository.AtualizarAsync(registro);

        await _auditService.LogAsync(clienteId, usuarioLogadoId, dto.Tipo == "Entrada" ? "ItemFinanceiro" : "ItemFinanceiroSaida",
            "EditarCategoria", dto.LancamentoId.ToString(),
            JsonSerializer.Serialize(new { categoria = categoriaAnterior }),
            JsonSerializer.Serialize(new { categoria = dto.CategoriaNova }));

        var similaresAtualizados = 0;
        if (dto.AplicarASimilares)
        {
            var descNorm = DescricaoMatcher.NormalizarExata(descricaoAlvo);
            var registrosCliente = await _registroRepository.ListarPorClienteAsync(clienteId);
            foreach (var r in registrosCliente)
            {
                var mudou = false;
                if (dto.Tipo == "Entrada")
                {
                    var alvos = r.Entradas.Where(e => e.Id != dto.LancamentoId && string.IsNullOrWhiteSpace(e.Categoria)
                        && DescricaoMatcher.NormalizarExata(e.Descricao) == descNorm).ToList();
                    foreach (var e in alvos)
                    {
                        e.Categoria = dto.CategoriaNova;
                        e.TipoCusto = tipoCustoNovo;
                        e.PendenteCategorizacao = false;
                        e.CategoriaSugerida = false;
                    }
                    if (alvos.Count > 0) { r.Entradas = new List<ItemFinanceiro>(r.Entradas); mudou = true; }
                    similaresAtualizados += alvos.Count;
                }
                else
                {
                    var alvos = r.Saidas.Where(s => s.Id != dto.LancamentoId && string.IsNullOrWhiteSpace(s.Categoria)
                        && DescricaoMatcher.NormalizarExata(s.Descricao) == descNorm).ToList();
                    foreach (var s in alvos)
                    {
                        s.Categoria = dto.CategoriaNova;
                        s.TipoCusto = tipoCustoNovo;
                        s.PendenteCategorizacao = false;
                        s.CategoriaSugerida = false;
                    }
                    if (alvos.Count > 0) { r.Saidas = new List<ItemFinanceiroSaida>(r.Saidas); mudou = true; }
                    similaresAtualizados += alvos.Count;
                }

                if (!mudou) continue;
                r.SalvoEm = DateTime.UtcNow;
                r.AtualizadoEm = DateTime.UtcNow;
                await _registroRepository.AtualizarAsync(r);
            }

            if (similaresAtualizados > 0)
            {
                await _auditService.LogAsync(clienteId, usuarioLogadoId, dto.Tipo == "Entrada" ? "ItemFinanceiro" : "ItemFinanceiroSaida",
                    "EditarCategoriaEmLote", dto.LancamentoId.ToString(), null,
                    JsonSerializer.Serialize(new { categoria = dto.CategoriaNova, quantidade = similaresAtualizados }));
            }
        }

        return new EditarCategoriaLancamentoResultDto { CategoriaAnterior = categoriaAnterior, SimilaresAtualizados = similaresAtualizados };
    }

    // Resolve a ContaBancariaId: usa a fornecida ou, na ausência dela (ex.: baixa de conta a
    // pagar/receber cujo registro nunca teve conta vinculada), cai pra alguma conta do cliente.
    // Caixa é só uma PREFERÊNCIA de fallback (mantém o comportamento histórico de quem sempre
    // lançou tudo lá) — não é mais exigida: qualquer conta ativa do cliente serve. Nunca devolve
    // Guid.Empty — RegistroDiario.ContaBancariaId tem FK pra contas_bancarias, e gravar
    // Guid.Empty ali derruba a query com violação de FK (500 genérico pro usuário, sem pista
    // nenhuma do que houve). Só falha se o cliente não tiver NENHUMA conta bancária cadastrada.
    //
    // Quando contaBancariaId é fornecida (explícita no registro ou numa baixa), ela precisa
    // pertencer ao cliente e estar ativa — do contrário um payload adulterado conseguiria gravar
    // lançamentos numa conta de outro cliente, barrado só pela FK do banco (sem mensagem clara).
    private static Guid ResolverContaPadrao(List<ContaBancaria> contas, Guid? contaBancariaId)
    {
        if (contaBancariaId.HasValue && contaBancariaId.Value != Guid.Empty)
            return ValidarContaVinculada(contas, contaBancariaId.Value);

        var padrao = contas.FirstOrDefault(c => c.Tipo == "Caixa" && c.Ativa)
            ?? contas.FirstOrDefault(c => c.Ativa)
            ?? contas.FirstOrDefault();
        if (padrao != null)
            return padrao.Id;

        throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS,
            "Este cliente ainda não tem nenhuma conta bancária cadastrada. Cadastre uma em Configurações antes de continuar.");
    }

    private static Guid ValidarContaVinculada(List<ContaBancaria> contas, Guid? contaBancariaId)
    {
        if (!contaBancariaId.HasValue || contaBancariaId.Value == Guid.Empty)
            return Guid.Empty;

        var conta = contas.FirstOrDefault(c => c.Id == contaBancariaId.Value)
            ?? throw new ApiException(403, CodigoRetorno.ACESSO_NEGADO, "Conta bancária não pertence a este cliente.");
        if (!conta.Ativa)
            throw new ApiException(400, CodigoRetorno.CONTA_INATIVA, "A conta bancária selecionada está inativa.");

        return conta.Id;
    }

    private static List<ContaProvisionada> AplicarBaixaAutomatica(List<ContaProvisionada> contas, DateOnly data)
    {
        foreach (var c in contas)
        {
            if (c.DataVencimento.HasValue && c.DataVencimento.Value == data && !c.Pago)
                c.Pago = true;
        }
        return contas;
    }

    // D7: detecta transições de pago comparando estado anterior com o novo, ajusta DataBaixa.
    private static decimal AplicarBaixaFinanceira(
        List<ContaProvisionada> antes, List<ContaProvisionada> depois, DateOnly data, bool isReceber)
    {
        decimal delta = 0m;
        var sinal = isReceber ? 1m : -1m;

        for (int i = 0; i < depois.Count; i++)
        {
            var nova = depois[i];
            var pagaAntes = i < antes.Count && antes[i].Pago;

            if (nova.Pago && !pagaAntes)
            {
                // Respeita a data de pagamento explícita (MesclarContas já a carregou aqui) — só cai
                // pra "data do save" quando o cliente não informou nenhuma.
                nova.DataBaixa ??= data;
                // ValorRealizado cobre juros/multa/desconto: o que de fato moveu pode ser diferente do
                // Valor do título (que nunca muda — é a referência usada pra casar o item depois).
                var valorEfetivo = nova.ValorRealizado ?? nova.Valor;
                // Vinculada a um lançamento já existente: aquele dinheiro já está contado no saldo
                // via o lançamento em si — aplicar o delta aqui duplicaria o valor.
                if (!nova.LancamentoVinculadoId.HasValue)
                    delta += sinal * valorEfetivo;
            }
            else if (!nova.Pago && pagaAntes)
            {
                nova.DataBaixa = null;
                // Só reverte o delta se a baixa anterior realmente o aplicou (não vinculada).
                if (!antes[i].LancamentoVinculadoId.HasValue)
                    delta -= sinal * (antes[i].ValorRealizado ?? antes[i].Valor);
                nova.LancamentoVinculadoId = null;
                nova.ValorRealizado = null;
            }
            else if (nova.Pago && pagaAntes)
            {
                nova.DataBaixa = antes[i].DataBaixa;
            }
        }

        return delta;
    }

    // Protege contra o mesmo item sendo enviado duas vezes na mesma lista (ex.: um item já salvo
    // sendo reconcatenado com a lista existente no frontend). Id == Guid.Empty nunca é deduplicado:
    // lançamentos manuais antigos nunca tiveram id estável, então vários com Id vazio são itens
    // distintos de verdade, não duplicatas.
    private static List<T> DeduplicarPorId<T>(List<T> itens, Func<T, Guid> idDe)
    {
        var vistos = new HashSet<Guid>();
        var resultado = new List<T>();
        foreach (var item in itens)
        {
            var id = idDe(item);
            if (id != Guid.Empty && !vistos.Add(id)) continue;
            resultado.Add(item);
        }
        return resultado;
    }

    // Money Vision ("ajuste mexeu no DRE"): o ajuste de conciliação nunca vira receita/despesa — nem
    // se o Caixa reenviar o item sem o TipoCusto, nem se alguém lançar à mão com a categoria dele.
    private static string? TipoCustoPreservandoAjuste(string? tipoCusto, string? categoria) =>
        LancamentoFiltro.EhAjusteConciliacao(tipoCusto)
        || string.Equals(categoria?.Trim(), LancamentoFiltro.CategoriaAjusteSaldo, StringComparison.OrdinalIgnoreCase)
            ? LancamentoFiltro.TipoAjusteConciliacao
            : tipoCusto;

    private static void GarantirQueNaoEAjuste(string? tipoCusto)
    {
        if (LancamentoFiltro.EhAjusteConciliacao(tipoCusto))
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS,
                "Ajuste de conciliação não é reclassificável — se ele não faz mais sentido, desfaça o ajuste.");
    }

    // Money Vision ("Pagar fatura criou entrada no cartão sem saída"): o Caixa só conhece parte dos
    // campos de um lançamento — o que o servidor vinculou (pagamento/fatura, meta, financiamento,
    // contrapartida provisória) vem sempre do que já estava gravado, nunca some num save.
    internal static List<ItemFinanceiro> PreservarVinculos(List<ItemFinanceiro> antes, List<ItemFinanceiro> novos)
    {
        var porId = antes.Where(a => a.Id != Guid.Empty).GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First());
        foreach (var n in novos)
        {
            if (!porId.TryGetValue(n.Id, out var a)) continue;
            n.PagamentoFaturaId = a.PagamentoFaturaId;
            n.FaturaId = a.FaturaId;
            n.Provisoria = a.Provisoria;
            n.AjusteConfirmado = a.AjusteConfirmado;
            n.ContrapartidaConfirmada = a.ContrapartidaConfirmada;
        }
        GarantirPagamentosDeFatura(antes.Select(a => (a.Id, a.Descricao, a.Valor, a.PagamentoFaturaId)), novos.Select(n => (n.Id, n.Valor)));
        return novos;
    }

    internal static List<ItemFinanceiroSaida> PreservarVinculos(List<ItemFinanceiroSaida> antes, List<ItemFinanceiroSaida> novos)
    {
        var porId = antes.Where(a => a.Id != Guid.Empty).GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First());
        foreach (var n in novos)
        {
            if (!porId.TryGetValue(n.Id, out var a)) continue;
            n.PagamentoFaturaId = a.PagamentoFaturaId;
            n.FaturaId = a.FaturaId;
            n.DataCompraOriginal = a.DataCompraOriginal;
            n.OrigemMetaId = a.OrigemMetaId;
            n.MetaVinculadaId = a.MetaVinculadaId;
            n.OrigemFinanciamentoId = a.OrigemFinanciamentoId;
            n.Provisoria = a.Provisoria;
            n.AjusteConfirmado = a.AjusteConfirmado;
            n.ContrapartidaConfirmada = a.ContrapartidaConfirmada;
        }
        GarantirPagamentosDeFatura(antes.Select(a => (a.Id, a.Descricao, a.Valor, a.PagamentoFaturaId)), novos.Select(n => (n.Id, n.Valor)));
        return novos;
    }

    // Um lado de pagamento de fatura removido ou com outro valor pelo Caixa deixaria o outro lado
    // sozinho (dinheiro aparecendo no cartão sem sair de conta nenhuma).
    private static void GarantirPagamentosDeFatura(
        IEnumerable<(Guid Id, string Descricao, decimal Valor, Guid? PagamentoFaturaId)> antes, IEnumerable<(Guid Id, decimal Valor)> novos)
    {
        var valorNovo = novos.GroupBy(n => n.Id).ToDictionary(g => g.Key, g => g.First().Valor);
        foreach (var a in antes.Where(a => a.PagamentoFaturaId.HasValue))
        {
            if (valorNovo.TryGetValue(a.Id, out var v) && v == a.Valor) continue;
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS,
                $"\"{a.Descricao}\" é pagamento de fatura — para excluir, use o extrato da conta (os dois lados saem juntos).");
        }
    }

    private static ItemFinanceiro MapItemDto(ItemFinanceiroDto d) =>
        new()
        {
            Id = d.Id, Descricao = d.Descricao, Valor = d.Valor, Categoria = d.Categoria, TipoCusto = TipoCustoPreservandoAjuste(d.TipoCusto, d.Categoria),
            TransferenciaId = d.TransferenciaId, FitId = d.FitId, PendenteCategorizacao = d.PendenteCategorizacao,
        };

    private static ItemFinanceiroSaida MapSaidaDto(ItemFinanceiroSaidaDto d) =>
        new()
        {
            Id = d.Id, Descricao = d.Descricao, Valor = d.Valor, Categoria = d.Categoria, Subcategoria = d.Subcategoria,
            TipoCusto = TipoCustoPreservandoAjuste(d.TipoCusto, d.Categoria), TransferenciaId = d.TransferenciaId, FitId = d.FitId, PendenteCategorizacao = d.PendenteCategorizacao,
            ParcelamentoId = d.ParcelamentoId, NumeroParcela = d.NumeroParcela, TotalParcelas = d.TotalParcelas,
        };

    private static ContaProvisionada MapContaDto(ContaProvisionadaDto d, Guid? contaBancariaId = null) =>
        new()
        {
            // Todo item novo (Id vazio) ganha um Id de verdade aqui — nunca mais precisa regravar
            // o registro inteiro pra editar/excluir esse item especificamente (Fase 0.4).
            Id = d.Id == Guid.Empty ? Guid.NewGuid() : d.Id,
            Descricao = d.Descricao, Valor = d.Valor, DataVencimento = d.DataVencimento, Pago = d.Pago, Categoria = d.Categoria,
            RecorrenciaId = d.RecorrenciaId, DataBaixa = d.DataBaixa, ValorRealizado = d.ValorRealizado, ContaBancariaId = d.ContaBancariaId ?? contaBancariaId,
            LancamentoVinculadoId = d.LancamentoVinculadoId,
        };

    private static List<ContaProvisionada> MesclarContas(IReadOnlyCollection<ContaProvisionada> existentes, IReadOnlyCollection<ContaProvisionada> entradas)
    {
        var resultado = new List<ContaProvisionada>();

        foreach (var entrada in entradas)
        {
            var correspondencia = resultado.FirstOrDefault(c => EhMesmoItem(c, entrada))
                ?? existentes.FirstOrDefault(c => EhMesmoItem(c, entrada));

            if (correspondencia is null)
            {
                resultado.Add(new ContaProvisionada
                {
                    Id = entrada.Id,
                    Descricao = entrada.Descricao,
                    Valor = entrada.Valor,
                    DataVencimento = entrada.DataVencimento,
                    Pago = entrada.Pago,
                    Categoria = entrada.Categoria,
                    RecorrenciaId = entrada.RecorrenciaId,
                    DataBaixa = entrada.DataBaixa,
                    ValorRealizado = entrada.ValorRealizado,
                    ContaBancariaId = entrada.ContaBancariaId,
                    LancamentoVinculadoId = entrada.LancamentoVinculadoId,
                });
                continue;
            }

            correspondencia.Descricao = entrada.Descricao;
            correspondencia.Valor = entrada.Valor;
            correspondencia.DataVencimento = entrada.DataVencimento;
            correspondencia.Pago = entrada.Pago || correspondencia.Pago;
            correspondencia.Categoria = entrada.Categoria;
            correspondencia.RecorrenciaId = entrada.RecorrenciaId;
            correspondencia.DataBaixa = correspondencia.DataBaixa ?? entrada.DataBaixa;
            correspondencia.ValorRealizado = correspondencia.ValorRealizado ?? entrada.ValorRealizado;
            correspondencia.ContaBancariaId = entrada.ContaBancariaId;
            correspondencia.LancamentoVinculadoId = entrada.LancamentoVinculadoId ?? correspondencia.LancamentoVinculadoId;
            resultado.Add(correspondencia);
        }

        return resultado;
    }

    private static List<ContaProvisionada> FiltrarDuplicadas(IReadOnlyCollection<ContaProvisionada> entradas, IReadOnlyCollection<ContaProvisionada>? referencias)
    {
        if (referencias is null || referencias.Count == 0)
            return entradas.ToList();

        return entradas.Select(entrada =>
        {
            var duplicada = referencias.Any(referencia => EhMesmoItem(referencia, entrada));
            return new ContaProvisionada
            {
                Id = entrada.Id,
                Descricao = entrada.Descricao,
                Valor = entrada.Valor,
                DataVencimento = entrada.DataVencimento,
                Pago = duplicada ? false : entrada.Pago,
                Categoria = entrada.Categoria,
                RecorrenciaId = entrada.RecorrenciaId,
                DataBaixa = duplicada ? null : entrada.DataBaixa,
                ValorRealizado = duplicada ? null : entrada.ValorRealizado,
                ContaBancariaId = entrada.ContaBancariaId,
                LancamentoVinculadoId = duplicada ? null : entrada.LancamentoVinculadoId,
            };
        }).ToList();
    }

    private static void DesmarcarDuplicatas(List<ContaProvisionada> contas, IReadOnlyCollection<ContaProvisionada>? referencias)
    {
        if (referencias is null || referencias.Count == 0)
            return;

        foreach (var conta in contas)
        {
            var duplicada = referencias.Any(referencia => EhMesmoItem(referencia, conta));
            if (duplicada)
            {
                conta.Pago = false;
                conta.DataBaixa = null;
            }
        }
    }

    // Prefere casar por Id quando os dois lados têm um de verdade — único jeito seguro de
    // reconhecer o mesmo item quando valor/descrição mudam (ex.: baixa com desconto/juros, ou
    // edição). Itens legados (Id vazio de qualquer um dos lados) caem no heurístico antigo.
    private static bool EhMesmoItem(ContaProvisionada a, ContaProvisionada b) =>
        a.Id != Guid.Empty && b.Id != Guid.Empty
            ? a.Id == b.Id
            : a.Descricao == b.Descricao &&
              Math.Abs(a.Valor - b.Valor) < 0.01m &&
              a.DataVencimento == b.DataVencimento &&
              a.ContaBancariaId == b.ContaBancariaId;

    // Ocorrências de conta recorrente (RecorrenciaId preenchido) que estavam na lista antes do
    // merge e não estão mais depois — o cliente excluiu essa ocorrência específica.
    private static IEnumerable<(Guid RecorrenciaId, DateOnly DataVencimento)> OcorrenciasRecorrentesRemovidas(
        List<ContaProvisionada> antes, List<ContaProvisionada> depois) =>
        antes
            .Where(a => a.RecorrenciaId.HasValue && a.DataVencimento.HasValue)
            .Where(a => !depois.Any(d => d.RecorrenciaId == a.RecorrenciaId && d.DataVencimento == a.DataVencimento))
            .Select(a => (a.RecorrenciaId!.Value, a.DataVencimento!.Value))
            .Distinct();

    private static RegistroDto MapToDto(RegistroDiario r) => new()
    {
        Id = r.Id,
        ClienteId = r.ClienteId,
        ContaBancariaId = r.ContaBancariaId,
        Data = r.Data,
        Inicio = r.Inicio,
        Entradas = r.Entradas.Select(s => new ItemFinanceiroDto
        {
            Id = s.Id, Descricao = s.Descricao, Valor = s.Valor, Categoria = s.Categoria, TipoCusto = s.TipoCusto,
            TransferenciaId = s.TransferenciaId, FitId = s.FitId, PendenteCategorizacao = s.PendenteCategorizacao,
            ClassificadoPeloCliente = s.ClassificadoPeloCliente,
        }).ToList(),
        Saidas = r.Saidas.Select(s => new ItemFinanceiroSaidaDto
        {
            Id = s.Id, Descricao = s.Descricao, Valor = s.Valor, Categoria = s.Categoria, Subcategoria = s.Subcategoria,
            TipoCusto = s.TipoCusto, TransferenciaId = s.TransferenciaId, FitId = s.FitId, PendenteCategorizacao = s.PendenteCategorizacao,
            ClassificadoPeloCliente = s.ClassificadoPeloCliente,
            ParcelamentoId = s.ParcelamentoId, NumeroParcela = s.NumeroParcela, TotalParcelas = s.TotalParcelas,
        }).ToList(),
        ContasReceber = r.ContasReceber.Select(s => new ContaProvisionadaDto { Id = s.Id, Descricao = s.Descricao, Valor = s.Valor, DataVencimento = s.DataVencimento, Pago = s.Pago, Categoria = s.Categoria, RecorrenciaId = s.RecorrenciaId, DataBaixa = s.DataBaixa, ValorRealizado = s.ValorRealizado, ContaBancariaId = s.ContaBancariaId, LancamentoVinculadoId = s.LancamentoVinculadoId, OrigemFinanciamentoId = s.OrigemFinanciamentoId }).ToList(),
        ContasPagar = r.ContasPagar.Select(s => new ContaProvisionadaDto { Id = s.Id, Descricao = s.Descricao, Valor = s.Valor, DataVencimento = s.DataVencimento, Pago = s.Pago, Categoria = s.Categoria, RecorrenciaId = s.RecorrenciaId, DataBaixa = s.DataBaixa, ValorRealizado = s.ValorRealizado, ContaBancariaId = s.ContaBancariaId, LancamentoVinculadoId = s.LancamentoVinculadoId, OrigemFinanciamentoId = s.OrigemFinanciamentoId }).ToList(),
        SaldoFinal = r.SaldoFinal,
        SalvoEm = r.SalvoEm
    };
}
