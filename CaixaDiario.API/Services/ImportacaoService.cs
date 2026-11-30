using CaixaDiario.API.Data;
using CaixaDiario.API.DTOs.Importacao;
using CaixaDiario.API.DTOs.Transferencias;
using CaixaDiario.API.Enums;
using CaixaDiario.API.Exceptions;
using CaixaDiario.API.Models;
using CaixaDiario.API.Repositories.Interfaces;
using CaixaDiario.API.Services.Parsers;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaixaDiario.API.Services;

public class ImportacaoService : IImportacaoService
{
    private readonly IContaBancariaRepository _contaRepo;
    private readonly ITransacaoImportadaRepository _importRepo;
    private readonly IRegistroRepository _registroRepo;
    private readonly ICategoriaRepository _categoriaRepo;
    private readonly IRegraCategorizacaoRepository _regraRepo;
    private readonly ITransferenciaService _transferenciaService;
    private readonly IConciliacaoService _conciliacaoService;
    private readonly IFaturaRepository _faturaRepo;
    private readonly IParcelamentoDeteccaoService _parcelamentoDeteccaoService;
    private readonly IFaturaCartaoService _faturaCartaoService;
    private readonly IConciliacaoSaldoService? _conciliacaoSaldoService;
    private readonly IPeriodoExtratoRepository? _periodoExtratoRepo;
    private readonly AppDbContext _context;
    private readonly ILogger<ImportacaoService> _logger;

    public ImportacaoService(
        IContaBancariaRepository contaRepo,
        ITransacaoImportadaRepository importRepo,
        IRegistroRepository registroRepo,
        ICategoriaRepository categoriaRepo,
        IRegraCategorizacaoRepository regraRepo,
        ITransferenciaService transferenciaService,
        IConciliacaoService conciliacaoService,
        IFaturaRepository faturaRepo,
        IParcelamentoDeteccaoService parcelamentoDeteccaoService,
        AppDbContext context,
        ILogger<ImportacaoService> logger,
        IFaturaCartaoService faturaCartaoService,
        IConciliacaoSaldoService? conciliacaoSaldoService = null,
        IPeriodoExtratoRepository? periodoExtratoRepo = null)
    {
        _contaRepo = contaRepo;
        _importRepo = importRepo;
        _registroRepo = registroRepo;
        _categoriaRepo = categoriaRepo;
        _regraRepo = regraRepo;
        _transferenciaService = transferenciaService;
        _conciliacaoService = conciliacaoService;
        _faturaRepo = faturaRepo;
        _parcelamentoDeteccaoService = parcelamentoDeteccaoService;
        _context = context;
        _logger = logger;
        _faturaCartaoService = faturaCartaoService;
        _conciliacaoSaldoService = conciliacaoSaldoService;
        _periodoExtratoRepo = periodoExtratoRepo;
    }

    // Compra no cartão é sempre SAÍDA (dívida), estorno/crédito é sempre ENTRADA — mas bancos
    // divergem em que sinal bruto usam pra representar isso no arquivo (alguns exportam compra como
    // positivo, outros como negativo). Inverter sempre (como era antes) acertava uns bancos e
    // errava outros na mesma direção oposta. Decide pela MAIORIA: olha só as linhas que não parecem
    // pagamento/estorno (essas nunca invertem — são sempre Entrada) e vê se a maioria delas leu como
    // Entrada ou Saída na heurística genérica (sinal bruto do valor); se maioria leu Entrada, o
    // arquivo usa "positivo=compra" e precisa inverter; se maioria já leu Saída, o arquivo já usa a
    // convenção certa e não mexe.
    private static readonly string[] PalavrasPagamentoOuEstorno =
        { "PAGAMENTO", "PAGTO", "ESTORNO", "CREDITO", "CRÉDITO", "DEVOLUCAO", "DEVOLUÇÃO" };

    private static bool EhPossivelPagamentoOuEstorno(string descricao)
    {
        var upper = descricao.ToUpperInvariant();
        return PalavrasPagamentoOuEstorno.Any(upper.Contains);
    }

    // inverterManualmente: null = detecção automática (padrão); true/false = força o sentido,
    // ignorando a detecção — escape hatch pro usuário ("Inverter sinais" no preview) pra formatos
    // que a heurística de maioria não acerta.
    private static (List<TransacaoParseada> Parseadas, bool Inverteu) NormalizarSinalParaCartao(
        List<TransacaoParseada> parseadas, bool? inverterManualmente)
    {
        bool inverter;
        if (inverterManualmente.HasValue)
        {
            inverter = inverterManualmente.Value;
        }
        else
        {
            var comuns = parseadas.Where(t => !EhPossivelPagamentoOuEstorno(t.Descricao)).ToList();
            inverter = comuns.Count(t => t.Tipo == "Entrada") > comuns.Count(t => t.Tipo == "Saida");
        }

        var normalizadas = parseadas.Select(t =>
        {
            if (EhPossivelPagamentoOuEstorno(t.Descricao)) return t with { Tipo = "Entrada" };
            return inverter ? t with { Tipo = t.Tipo == "Entrada" ? "Saida" : "Entrada" } : t;
        }).ToList();

        return (normalizadas, inverter);
    }

    // Representação unificada de uma linha do arquivo, independente do formato de origem.
    // Indice = posição no arquivo, na mesma ordem em que o parser encontrou.
    // DataOriginal: só preenchida quando Data foi trocada pela data de fechamento/vencimento da
    // fatura (ver ReancorarParcelasNaFatura) — preserva a data real da compra pra exibição.
    private record TransacaoParseada(
        int Indice, DateOnly Data, decimal Valor, string Descricao, string Tipo, string? FitId, DateOnly? DataOriginal = null)
    {
        // Data da linha no arquivo — é ela que decide período e duplicata, nunca a data reancorada.
        public DateOnly DataArquivo => DataOriginal ?? Data;
    }

    // Money Vision ("parcelas somem quando o 'Até o dia' é anterior à data para onde a parcela é
    // movida"): prévia e importação decidem as linhas pela MESMA função. O período e a
    // deduplicação olham a data da linha no arquivo; a parcela só vai pro vencimento depois.
    private sealed record PlanoImportacao(
        List<TransacaoParseada> NoPeriodo, HashSet<int> JaImportadas, HashSet<Guid> Casados,
        List<TransacaoParseada> Novas, List<TransacaoParseada> EmPeriodoTravado, List<LinhaDescartadaDto> Descartadas);

    private static PlanoImportacao Planejar(
        ContaBancaria conta, List<TransacaoParseada> todas, DateOnly? dataInicio, DateOnly? dataFim,
        DateOnly? dataVencimentoFatura, List<RegistroDiario> registros, List<TransacaoImportada> historico)
    {
        bool NoIntervalo(TransacaoParseada t) =>
            (!dataInicio.HasValue || t.Data >= dataInicio.Value) && (!dataFim.HasValue || t.Data <= dataFim.Value);
        var periodo = $"{dataInicio:dd/MM/yyyy}–{dataFim:dd/MM/yyyy}";
        var descartadas = todas.Where(t => !NoIntervalo(t))
            .Select(t => Descartada(t, LinhaDescartadaDto.ForaDoPeriodo, $"fora do período {periodo}")).ToList();

        var noPeriodo = todas.Where(NoIntervalo).ToList();
        if (conta.Tipo == "CartaoCredito" && dataVencimentoFatura.HasValue)
            noPeriodo = ReancorarParcelasNaFatura(noPeriodo, dataVencimentoFatura.Value);

        var (jaImportadas, casados, casamento) = CasarComRazaoDetalhado(noPeriodo, registros, historico);
        var itens = registros
            .SelectMany(r => r.Entradas.Select(e => (e.Id, r.Data, e.Descricao)).Concat(r.Saidas.Select(s => (s.Id, r.Data, s.Descricao))))
            .GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First());
        foreach (var t in noPeriodo.Where(t => jaImportadas.Contains(t.Indice)))
        {
            var detalhe = casamento.TryGetValue(t.Indice, out var id) && itens.TryGetValue(id, out var item)
                ? $"já importada: \"{item.Descricao}\" em {item.Data:dd/MM/yyyy}"
                : "já importada antes";
            descartadas.Add(Descartada(t, LinhaDescartadaDto.Duplicata, detalhe));
        }

        var todasNovas = noPeriodo.Where(t => !jaImportadas.Contains(t.Indice)).ToList();
        var emPeriodoTravado = todasNovas.Where(t => PeriodoConferido.Travado(conta, t.Data)).ToList();
        descartadas.AddRange(emPeriodoTravado.Select(t =>
            Descartada(t, LinhaDescartadaDto.PeriodoConferido, $"período conferido até {conta.TravadoAte:dd/MM/yyyy}")));

        return new PlanoImportacao(noPeriodo, jaImportadas, casados, todasNovas.Except(emPeriodoTravado).ToList(),
            emPeriodoTravado, descartadas.OrderBy(d => d.Data).ToList());
    }

    private static LinhaDescartadaDto Descartada(TransacaoParseada t, string motivo, string detalhe) => new()
    {
        Data = t.DataArquivo, Descricao = t.Descricao, Valor = t.Tipo == "Saida" ? -t.Valor : t.Valor, Motivo = motivo, Detalhe = detalhe,
    };

    private static string ResumoDescartadas(List<LinhaDescartadaDto> descartadas)
    {
        var partes = new List<string>();
        void Parte(string motivo, string texto)
        {
            var qtd = descartadas.Count(d => d.Motivo == motivo);
            if (qtd > 0) partes.Add($"{qtd} {texto}");
        }
        Parte(LinhaDescartadaDto.Duplicata, "já importada(s)");
        Parte(LinhaDescartadaDto.ForaDoPeriodo, "fora do período escolhido");
        Parte(LinhaDescartadaDto.PeriodoConferido, "no período conferido");
        return partes.Count == 0 ? "o arquivo não tem linhas" : string.Join(", ", partes);
    }

    // ── Preview (não persiste nada) — resumo agregado, sem listar linha por linha ────────────
    public async Task<PreviewImportacaoDto> PreviewAsync(
        Guid contaBancariaId, Guid usuarioLogadoId, string perfil, IFormFile arquivo,
        DateOnly? dataInicio, DateOnly? dataFim, bool? inverterSinaisManualmente = null, DateOnly? dataVencimentoFatura = null)
    {
        var conta = await ObterContaComAcesso(contaBancariaId, usuarioLogadoId, perfil);
        var todasParseadas = ParsearArquivoValidando(arquivo, out var saldosBanco);
        var sinalInvertido = false;
        if (conta.Tipo == "CartaoCredito")
            (todasParseadas, sinalInvertido) = NormalizarSinalParaCartao(todasParseadas, inverterSinaisManualmente);

        var dataInicioArquivo = todasParseadas.Min(t => t.Data);
        var dataFimArquivo = todasParseadas.Max(t => t.Data);

        var registrosAtivos = (await _registroRepo.ListarPorContaAsync(contaBancariaId))
            .Where(r => !r.Excluido)
            .ToList();
        var historico = await _importRepo.ListarPorContaAsync(contaBancariaId);
        var chavesImportadasAntes = ColetarChavesImportadas(historico);

        var plano = Planejar(conta, todasParseadas, dataInicio, dataFim,
            conta.Tipo == "CartaoCredito" ? dataVencimentoFatura : null, registrosAtivos, historico);
        var (parseadas, jaImportadas, casados, novas, emPeriodoTravado) = (plano.NoPeriodo, plano.JaImportadas, plano.Casados, plano.Novas, plano.EmPeriodoTravado);
        var periodos = _periodoExtratoRepo != null ? await _periodoExtratoRepo.ListarPorContaAsync(contaBancariaId) : new List<PeriodoExtrato>();
        var diasComExtratoAntes = ConciliacaoSaldoCalculo.DiasComExtrato(periodos, historico, registrosAtivos);
        var conciliaveis = IdentificarConciliaveis(novas, registrosAtivos);

        var candidatosDuplicata = IdentificarCandidatosDuplicata(
            novas.Where(t => !conciliaveis.Contains(t.Indice)).ToList(), registrosAtivos, chavesImportadasAntes, casados);

        return new PreviewImportacaoDto
        {
            TotalEncontradas = parseadas.Count,
            TotalJaImportadas = jaImportadas.Count,
            TotalNovas = novas.Count,
            LinhasDescartadas = plano.Descartadas,
            TotalConciliarAoImportar = conciliaveis.Count,
            TotalEntradas = novas.Where(t => t.Tipo == "Entrada").Sum(t => t.Valor),
            TotalSaidas = novas.Where(t => t.Tipo == "Saida").Sum(t => t.Valor),
            QuantidadeEntradas = novas.Count(t => t.Tipo == "Entrada"),
            QuantidadeSaidas = novas.Count(t => t.Tipo == "Saida"),
            SinalInvertidoParaCartao = sinalInvertido,
            DataInicioArquivo = dataInicioArquivo.ToString("yyyy-MM-dd"),
            DataFimArquivo = dataFimArquivo.ToString("yyyy-MM-dd"),
            DuplicatasManuais = MapearDuplicatasManuais(novas, candidatosDuplicata),
            DuplicatasEntreArquivos = MapearDuplicatasEntreArquivos(novas, candidatosDuplicata),
            Cobertura = CalcularCobertura(parseadas.Count > 0 ? parseadas : todasParseadas, diasComExtratoAntes),
            AusentesNoArquivo = AusentesNoArquivo(conta, parseadas, registrosAtivos, casados, chavesImportadasAntes)
                .Where(a => !PeriodoConferido.Travado(conta, a.Data)).ToList(),
            SaldoBancoArquivo = saldosBanco.LastOrDefault(),
            TravadoAte = conta.TravadoAte,
            LinhasEmPeriodoTravado = emPeriodoTravado.OrderBy(t => t.Data).Select(t => new CaixaDiario.API.DTOs.ConciliacaoSaldo.LinhaDiagnosticoDto
            {
                Data = t.Data, Descricao = t.Descricao, Valor = t.Tipo == "Saida" ? -t.Valor : t.Valor,
            }).ToList(),
        };
    }

    private static List<DuplicataManualDto> MapearDuplicatasManuais(
        List<TransacaoParseada> novas, Dictionary<int, (ItemSemFitId Candidato, bool VeioDeImportacaoAnterior)> candidatosDuplicata) =>
        candidatosDuplicata.Where(kv => !kv.Value.VeioDeImportacaoAnterior)
            .Select(kv =>
            {
                var t = novas.First(x => x.Indice == kv.Key);
                return new DuplicataManualDto
                {
                    TransacaoIndice = kv.Key, DescricaoBanco = t.Descricao, DataBanco = t.Data.ToString("yyyy-MM-dd"),
                    Valor = t.Valor, Tipo = t.Tipo, LancamentoManualId = kv.Value.Candidato.ItemId,
                    DescricaoManual = kv.Value.Candidato.Descricao, DataManual = kv.Value.Candidato.Data.ToString("yyyy-MM-dd"),
                };
            })
            .OrderBy(d => d.TransacaoIndice)
            .ToList();

    private static List<DuplicataEntreArquivosDto> MapearDuplicatasEntreArquivos(
        List<TransacaoParseada> novas, Dictionary<int, (ItemSemFitId Candidato, bool VeioDeImportacaoAnterior)> candidatosDuplicata) =>
        candidatosDuplicata.Where(kv => kv.Value.VeioDeImportacaoAnterior)
            .Select(kv =>
            {
                var t = novas.First(x => x.Indice == kv.Key);
                return new DuplicataEntreArquivosDto
                {
                    TransacaoIndice = kv.Key, DescricaoBanco = t.Descricao, DataBanco = t.Data.ToString("yyyy-MM-dd"),
                    Valor = t.Valor, Tipo = t.Tipo,
                    DescricaoJaImportada = kv.Value.Candidato.Descricao, DataJaImportada = kv.Value.Candidato.Data.ToString("yyyy-MM-dd"),
                };
            })
            .OrderBy(d => d.TransacaoIndice)
            .ToList();

    // Versão só-leitura de ColetarProvisorias+ReconciliarProvisoria, pro Preview não precisar
    // persistir nada — identifica quais das "novas" vão casar com uma provisória 1:1 ao importar
    // de verdade (mesma regra: só concilia quando há exatamente 1 candidata).
    private static HashSet<int> IdentificarConciliaveis(List<TransacaoParseada> novas, List<RegistroDiario> registrosAtivos)
    {
        var pool = ColetarProvisorias(registrosAtivos);
        var indices = new HashSet<int>();
        foreach (var t in novas)
        {
            var candidatas = pool.Where(p => p.Tipo == t.Tipo
                && Math.Abs(p.Valor - t.Valor) < 0.01m
                && DiferencaDiasUteis(p.Registro.Data, t.Data) <= 2)
                .ToList();
            if (candidatas.Count != 1) continue;
            pool.Remove(candidatas[0]);
            indices.Add(t.Indice);
        }
        return indices;
    }

    // ── Fase 1.7: duplicata contra lançamento manual / entre dois arquivos importados ───────────
    // Candidato = item real (Entrada/Saída) sem FitId, na mesma conta, do mesmo sentido, valor
    // ±R$0,01 e data ±2 dias de uma transação do arquivo. Dois cenários (distinguidos por já ter
    // ou não uma linha correspondente no histórico de TransacaoImportada):
    // - Sem histórico de importação => é genuinamente MANUAL => oferece Mesclar/Importar como novo.
    // - Com histórico de importação (ex.: veio de um CSV/XLSX anterior, sem FitId) => é uma
    //   provável duplicata ENTRE ARQUIVOS (ex.: CSV + OFX do mesmo banco) => só sinaliza, sempre importa.
    private sealed record ItemSemFitId(RegistroDiario Registro, string Tipo, Guid ItemId, decimal Valor, string Descricao, DateOnly Data);

    // "casados" são os lançamentos que CasarComRazao já deu a uma linha do PRÓPRIO arquivo — sem
    // isso, o excedente de duas transações idênticas no arquivo (uma já no razão, outra
    // genuinamente nova) acharia a mesma instância do razão como "duplicata manual" da segunda,
    // quando ela já foi "gasta" pela primeira. Pular aqui é o que impede a mescla indevida.
    private static List<ItemSemFitId> ColetarItensSemFitId(List<RegistroDiario> registros, HashSet<Guid> casados)
    {
        var lista = new List<ItemSemFitId>();
        foreach (var r in registros)
        {
            foreach (var e in r.Entradas.Where(e => e.FitId == null && !e.Provisoria && !casados.Contains(e.Id)))
                lista.Add(new ItemSemFitId(r, "Entrada", e.Id, e.Valor, e.Descricao, r.Data));
            foreach (var s in r.Saidas.Where(s => s.FitId == null && !s.Provisoria && !casados.Contains(s.Id)))
                lista.Add(new ItemSemFitId(r, "Saida", s.Id, s.Valor, s.Descricao, r.Data));
        }
        return lista;
    }

    private static HashSet<(DateOnly, string, decimal, string)> ColetarChavesImportadas(List<TransacaoImportada> historico) =>
        historico.Where(t => t.FitId == null)
            .Select(t => ChaveOcorrencia(t.Data, t.Tipo, t.Valor, t.Descricao))
            .ToHashSet();

    // Pool em memória (igual ColetarProvisorias) — cada lançamento sem FitId só pode ser
    // reivindicado por UMA transação do arquivo, a de melhor match (menor diferença de dias, depois
    // de valor), pra não sugerir o mesmo manual pra duas linhas do arquivo.
    private static Dictionary<int, (ItemSemFitId Candidato, bool VeioDeImportacaoAnterior)> IdentificarCandidatosDuplicata(
        List<TransacaoParseada> transacoes, List<RegistroDiario> registros,
        HashSet<(DateOnly, string, decimal, string)> chavesImportadasAntes, HashSet<Guid> casados)
    {
        var disponiveis = ColetarItensSemFitId(registros, casados);
        var resultado = new Dictionary<int, (ItemSemFitId, bool)>();

        foreach (var t in transacoes.OrderBy(t => t.Indice))
        {
            var candidatas = disponiveis.Where(c => c.Tipo == t.Tipo
                && Math.Abs(c.Valor - t.Valor) < 0.01m
                && Math.Abs(c.Data.DayNumber - t.Data.DayNumber) <= 2)
                .ToList();
            if (candidatas.Count == 0) continue;

            var melhor = candidatas
                .OrderBy(c => Math.Abs(c.Data.DayNumber - t.Data.DayNumber))
                .ThenBy(c => Math.Abs(c.Valor - t.Valor))
                .First();

            var veioDeImportacaoAnterior = chavesImportadasAntes.Contains(ChaveOcorrencia(melhor.Data, melhor.Tipo, melhor.Valor, melhor.Descricao));
            resultado[t.Indice] = (melhor, veioDeImportacaoAnterior);
            disponiveis.Remove(melhor);
        }

        return resultado;
    }

    // Money Vision: "data da parcela vs. competência" — uma parcela com numero > 1 é sempre
    // cobrança DESTA fatura, nunca uma transação nova na data embutida na descrição (que é a da
    // COMPRA original, podendo ser meses antes). A parcela 1 fica como está: é a compra em si,
    // acontecendo de verdade no ciclo desta fatura. DataOriginal só é gravada quando a data muda
    // de verdade — reimportar um arquivo cuja data já bate com dataEfetivaFatura não marca nada.
    // Decisão Money Vision (regime de caixa): TODA parcela, inclusive a 1/N, cai na data de
    // VENCIMENTO da fatura — é quando o dinheiro sai. A data da compra fica em DataOriginal
    // (→ DataCompraOriginal, "compra em 29/09").
    private static List<TransacaoParseada> ReancorarParcelasNaFatura(List<TransacaoParseada> parseadas, DateOnly dataVencimentoFatura) =>
        parseadas.Select(t =>
        {
            if (t.Tipo != "Saida") return t;
            var parcela = ParcelaDescricaoParser.TentarExtrair(t.Descricao);
            if (parcela == null || t.Data == dataVencimentoFatura) return t;
            return t with { Data = dataVencimentoFatura, DataOriginal = t.Data };
        }).ToList();

    // Move/atualiza o item manual em vez de criar um novo: mantém Categoria/TipoCusto/vínculos/
    // Valor do manual, grava FitId/Descricao do banco. Quando a data muda, move o item entre os
    // dois RegistroDiario — registrosTocados acumula os dias cujo total de entradas/saídas mudou de
    // verdade (precisam ter o próprio SaldoFinal recalculado); a cadeia de Inicio dos dias seguintes
    // é responsabilidade do RecalcularContaInteiraAsync chamado no fim do método, não daqui.
    private static void AplicarMergeComManual(
        RegistroDiario registroDestino, TransacaoParseada t, ItemSemFitId candidato, HashSet<RegistroDiario> registrosTocados)
    {
        var moveu = candidato.Registro.Data != t.Data;

        if (candidato.Tipo == "Entrada")
        {
            var item = candidato.Registro.Entradas.First(e => e.Id == candidato.ItemId);
            item.FitId = t.FitId;
            item.Descricao = t.Descricao;
            if (moveu)
            {
                candidato.Registro.Entradas = candidato.Registro.Entradas.Where(e => e.Id != item.Id).ToList();
                registroDestino.Entradas = new List<ItemFinanceiro>(registroDestino.Entradas) { item };
            }
            else
            {
                candidato.Registro.Entradas = new List<ItemFinanceiro>(candidato.Registro.Entradas);
            }
        }
        else
        {
            var item = candidato.Registro.Saidas.First(s => s.Id == candidato.ItemId);
            item.FitId = t.FitId;
            item.Descricao = t.Descricao;
            if (moveu)
            {
                candidato.Registro.Saidas = candidato.Registro.Saidas.Where(s => s.Id != item.Id).ToList();
                registroDestino.Saidas = new List<ItemFinanceiroSaida>(registroDestino.Saidas) { item };
            }
            else
            {
                candidato.Registro.Saidas = new List<ItemFinanceiroSaida>(candidato.Registro.Saidas);
            }
        }

        candidato.Registro.SalvoEm = DateTime.UtcNow;
        registroDestino.SalvoEm = DateTime.UtcNow;

        if (moveu)
        {
            registrosTocados.Add(candidato.Registro);
            registrosTocados.Add(registroDestino);
        }
    }

    // ── Importar (lança direto no RegistroDiario — afeta saldo na hora) ──────────
    public async Task<ResultadoImportacaoDto> ImportarArquivoAsync(
        Guid contaBancariaId, Guid usuarioLogadoId, string perfil, IFormFile arquivo,
        DateOnly? dataInicio, DateOnly? dataFim, List<ResolucaoDuplicataDto>? resolucoesDuplicatas = null,
        string? banco = null, DateOnly? dataVencimentoFatura = null, DateOnly? dataFechamentoFatura = null,
        string? competenciaFatura = null, bool? inverterSinaisManualmente = null,
        OpcoesConciliacaoImportacaoDto? opcoesConciliacao = null)
    {
        var conta = await ObterContaComAcesso(contaBancariaId, usuarioLogadoId, perfil);
        var parseadas = ParsearArquivoValidando(arquivo, out var saldosBanco);
        opcoesConciliacao ??= new OpcoesConciliacaoImportacaoDto();
        if (conta.Tipo == "CartaoCredito") (parseadas, _) = NormalizarSinalParaCartao(parseadas, inverterSinaisManualmente);

        if (conta.Tipo == "CartaoCredito")
        {
            if (string.IsNullOrWhiteSpace(banco))
                throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Informe o cartão/banco desta fatura.", "banco");
            if (!dataVencimentoFatura.HasValue)
                throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Informe o vencimento desta fatura.", "dataVencimentoFatura");

        }

        var registros = (await _registroRepo.ListarPorContaAsync(contaBancariaId))
            .Where(r => !r.Excluido)
            .ToList();
        var historico = await _importRepo.ListarPorContaAsync(contaBancariaId);
        var chavesImportadasAntes = ColetarChavesImportadas(historico);

        var plano = Planejar(conta, parseadas, dataInicio, dataFim, dataVencimentoFatura, registros, historico);
        parseadas = plano.NoPeriodo;
        var (jaImportadas, casados, aImportar) = (plano.JaImportadas, plano.Casados, plano.Novas);
        var ignoradasPeriodoConferido = plano.EmPeriodoTravado.Count;
        if (aImportar.Count == 0 && ignoradasPeriodoConferido > 0 && opcoesConciliacao.ExcluirAusentes.Count == 0)
            throw new ApiException(409, CodigoRetorno.PERIODO_CONFERIDO,
                $"Todas as linhas novas estão no período conferido até {conta.TravadoAte:dd/MM/yyyy} — reabra o período para importá-las.",
                detalhes: new PeriodoConferidoErroDto(conta.Id, conta.Nome, conta.TravadoAte!.Value, conta.TravadoPorConsultor));

        // Money Vision ("período sobreposto"): reimportar um extrato que já está todo no app ainda
        // serve pra conciliar o saldo e pra excluir o que sumiu dele — só não há o que lançar.
        var temConciliacao = saldosBanco.Count > 0 || opcoesConciliacao.SaldoBancoInformado.HasValue || opcoesConciliacao.ExcluirAusentes.Count > 0;
        if (aImportar.Count == 0 && (conta.Tipo == "CartaoCredito" || !temConciliacao))
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS,
                $"Nenhuma linha nova para importar: {ResumoDescartadas(plano.Descartadas)}.",
                detalhes: plano.Descartadas);

        // Lote inteiro numa transação só: antes, uma falha no meio da importação (ex.: o próprio
        // bug do parcelamento) deixava a fatura e alguns lançamentos gravados pela metade — uma
        // reimportação "Já importada" fantasma que nem aparecia nem podia ser completada de novo.
        await using var transacao = _context.Database.IsRelational()
            ? await _context.Database.BeginTransactionAsync() : null;

        // Cartão: cada importação é UMA fatura — todas as compras do arquivo (nunca particionadas
        // por mês-calendário) se ligam a ela via ItemFinanceiroSaida.FaturaId (ver Models/Fatura.cs).
        Fatura? fatura = null;
        if (conta.Tipo == "CartaoCredito")
        {
            var competencia = string.IsNullOrWhiteSpace(competenciaFatura)
                ? $"{dataVencimentoFatura!.Value.Year:D4}-{dataVencimentoFatura.Value.Month:D2}"
                : competenciaFatura!.Trim();

            // Mesmo banco + competência nesta conta: reaproveita a fatura já existente em vez de
            // criar outra — senão cada reimportação (ex.: completar depois de um erro) duplicava a
            // fatura e os itens antigos ficavam "órfãos" numa fatura diferente da nova.
            fatura = (await _faturaRepo.ListarPorContaAsync(conta.Id))
                .FirstOrDefault(f => string.Equals(f.Banco, banco!.Trim(), StringComparison.OrdinalIgnoreCase) && f.Competencia == competencia);
            if (fatura == null)
            {
                fatura = await _faturaRepo.AdicionarAsync(new Fatura
                {
                    Id = Guid.NewGuid(),
                    ClienteId = conta.ClienteId,
                    ContaBancariaId = conta.Id,
                    Banco = banco!.Trim(),
                    Competencia = competencia,
                    DataFechamento = dataFechamentoFatura,
                    DataVencimento = dataVencimentoFatura!.Value,
                    CriadoEm = DateTime.UtcNow,
                });
            }
        }

        var conciliaveis = IdentificarConciliaveis(aImportar, registros);
        var candidatosDuplicata = IdentificarCandidatosDuplicata(
            aImportar.Where(t => !conciliaveis.Contains(t.Indice)).ToList(), registros, chavesImportadasAntes, casados);
        var resolucoesPorIndice = (resolucoesDuplicatas ?? new List<ResolucaoDuplicataDto>())
            .ToDictionary(r => r.TransacaoIndice, r => r.Acao);
        var registrosTocadosPorMerge = new HashSet<RegistroDiario>();
        var totalMescladasComManual = 0;
        var totalDuplicatasEntreArquivosSinalizadas = 0;
        var totalDuplicatasEntreArquivosIgnoradas = 0;

        var registrosPorData = registros.ToDictionary(r => r.Data);
        var categoriasPorNome = (await _categoriaRepo.ListarTodasPorClienteAsync(conta.ClienteId)).ToDictionary(c => c.Nome, c => c.Tipo);
        var regrasPorTipo = (await _regraRepo.ListarAtivasPorContaAsync(contaBancariaId))
            .GroupBy(r => r.Tipo)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.Ordem).ToList());
        var historicoCategorias = ConstruirHistoricoCategorias(registros);
        var auditoria = new List<TransacaoImportada>();
        // (data, itemId) dos itens que uma regra de Transferência casou — convertidos só depois que
        // TODOS os registros do lote já foram salvos (ConverterLancamentoAsync precisa achar o
        // lançamento por conta+data já persistido).
        var aConverterEmTransferencia = new List<(DateOnly Data, Guid ItemId, RegraCategorizacao Regra)>();
        var pendentes = 0;
        var categorizadasPorRegra = 0;
        var conciliadasTransferencia = 0;
        var ambiguasTransferencia = 0;
        var parcelamentosDetectados = new List<ParcelamentoDetectadoResumoDto>();
        var avisosParcelamento = new List<string>();

        // Provisórias já existentes nesta conta (contrapartida de Transferência criada antes do
        // extrato real chegar — ver TransferenciaService.ConverterLancamentoAsync). Cada uma só pode
        // casar com UMA transação do arquivo — é removida do pool assim que conciliada.
        var provisorias = ColetarProvisorias(registros);
        var registrosTocadosPorConciliacao = new HashSet<RegistroDiario>();

        foreach (var grupo in aImportar.GroupBy(t => t.Data).OrderBy(g => g.Key))
        {
            var data = grupo.Key;
            bool novo;
            RegistroDiario registro;
            if (registrosPorData.TryGetValue(data, out var existente))
            {
                registro = existente;
                novo = false;
            }
            else
            {
                var anterior = registros
                    .Where(r => r.Data < data)
                    .OrderByDescending(r => r.Data)
                    .FirstOrDefault();
                var saldoBase = anterior?.SaldoFinal ?? conta.SaldoInicial;

                registro = new RegistroDiario
                {
                    Id = Guid.NewGuid(),
                    ClienteId = conta.ClienteId,
                    ContaBancariaId = conta.Id,
                    Data = data,
                    Inicio = saldoBase,
                    Entradas = new(),
                    Saidas = new(),
                    ContasReceber = new(),
                    ContasPagar = new(),
                    SaldoFinal = saldoBase,
                    CriadoEm = DateTime.UtcNow,
                    SalvoEm = DateTime.UtcNow,
                    UsuarioAtualizacao = "importacao",
                };
                novo = true;
                registrosPorData[data] = registro;
                registros.Add(registro);
            }

            foreach (var t in grupo)
            {
                var candidatas = provisorias.Where(p => p.Tipo == t.Tipo
                    && Math.Abs(p.Valor - t.Valor) < 0.01m
                    && DiferencaDiasUteis(p.Registro.Data, t.Data) <= 2)
                    .ToList();

                if (candidatas.Count == 1)
                {
                    // Concilia: a provisória assume os dados reais (descrição, FitId) em vez de criar
                    // um lançamento novo — é isso que impede o Pix de virar 2 entradas (bug original).
                    ReconciliarProvisoria(candidatas[0], t);
                    provisorias.Remove(candidatas[0]);
                    registrosTocadosPorConciliacao.Add(candidatas[0].Registro);
                    conciliadasTransferencia++;
                    auditoria.Add(new TransacaoImportada
                    {
                        Id = Guid.NewGuid(), ContaBancariaId = conta.Id, ClienteId = conta.ClienteId,
                        Data = t.Data, Valor = t.Valor, Descricao = t.Descricao, FitId = t.FitId,
                        Tipo = t.Tipo, Status = "Confirmada", ImportadoEm = DateTime.UtcNow,
                    });
                    continue;
                }
                if (candidatas.Count > 1)
                {
                    // Mais de uma candidata pro mesmo valor/sentido/janela — não decide sozinho
                    // (ex.: dois Pix iguais no mesmo dia). Importa normal, pendente de classificação.
                    ambiguasTransferencia++;
                }

                if (candidatosDuplicata.TryGetValue(t.Indice, out var duplicata))
                {
                    if (duplicata.VeioDeImportacaoAnterior)
                    {
                        // Item 3.1: provável duplicata entre dois arquivos (ex.: CSV + OFX do mesmo
                        // banco) — por padrão NÃO importa (diferente da duplicata manual, que por
                        // padrão mescla); só entra se o usuário resolveu explicitamente "Importar".
                        totalDuplicatasEntreArquivosSinalizadas++;
                        if (resolucoesPorIndice.GetValueOrDefault(t.Indice, "Ignorar") != "Importar")
                        {
                            totalDuplicatasEntreArquivosIgnoradas++;
                            continue;
                        }
                    }
                    else if (resolucoesPorIndice.GetValueOrDefault(t.Indice, "Mesclar") == "Mesclar")
                    {
                        // Duplicata de lançamento MANUAL — padrão é mesclar: mantém Categoria/
                        // TipoCusto/vínculos/Valor do manual, só grava FitId/Descrição/Data do banco.
                        AplicarMergeComManual(registro, t, duplicata.Candidato, registrosTocadosPorMerge);
                        totalMescladasComManual++;
                        auditoria.Add(new TransacaoImportada
                        {
                            Id = Guid.NewGuid(), ContaBancariaId = conta.Id, ClienteId = conta.ClienteId,
                            Data = t.Data, Valor = t.Valor, Descricao = t.Descricao, FitId = t.FitId,
                            Tipo = t.Tipo, Status = "Confirmada", ImportadoEm = DateTime.UtcNow,
                        });
                        continue;
                    }
                    // "ImportarComoNovo": segue o fluxo normal abaixo, cria um lançamento novo.
                }

                var regraCorrespondente = regrasPorTipo.TryGetValue(t.Tipo, out var regrasDoTipo)
                    ? regrasDoTipo.FirstOrDefault(r => DescricaoMatcher.Casa(r.CriterioTipo, r.CriterioValor, t.Descricao))
                    : null;
                var itemId = Guid.NewGuid();

                if (t.Tipo == "Entrada")
                {
                    // Item 3.4: prioridade regra do cliente (confirma sozinha) → histórico do cliente
                    // ≥2x com a mesma categoria → dicionário padrão — as duas últimas só SUGEREM
                    // (CategoriaSugerida=true, ainda pendente de confirmação). Regra de Transferência
                    // entra pendente por ora — a conversão de verdade só acontece depois que este
                    // registro for salvo (precisa de um Id persistido).
                    var categorizadaPorRegra = regraCorrespondente is { AcaoTipo: "Categoria" };
                    string? categoriaEntrada = null;
                    var sugeridaEntrada = false;
                    bool pendenteEntrada;

                    if (categorizadaPorRegra)
                    {
                        categoriaEntrada = regraCorrespondente!.Categoria;
                        pendenteEntrada = false;
                        categorizadasPorRegra++;
                    }
                    else if (historicoCategorias.TryGetValue(("Entrada", NormalizarDescricao(t.Descricao)), out var catHistEntrada))
                    {
                        categoriaEntrada = catHistEntrada;
                        sugeridaEntrada = true;
                        pendenteEntrada = true;
                        pendentes++;
                    }
                    else if (SugerirCategoriaPorPalavraChave(t.Descricao) is { } catDicEntrada)
                    {
                        categoriaEntrada = catDicEntrada;
                        sugeridaEntrada = true;
                        pendenteEntrada = true;
                        pendentes++;
                    }
                    else
                    {
                        pendenteEntrada = true;
                        pendentes++;
                    }

                    registro.Entradas.Add(new ItemFinanceiro
                    {
                        Id = itemId,
                        Descricao = t.Descricao,
                        Valor = t.Valor,
                        FitId = t.FitId,
                        Categoria = categoriaEntrada,
                        TipoCusto = categoriaEntrada != null
                            && categoriasPorNome.TryGetValue(categoriaEntrada, out var tcEntrada) ? tcEntrada : null,
                        RegraCategorizacaoId = categorizadaPorRegra ? regraCorrespondente!.Id : null,
                        PendenteCategorizacao = pendenteEntrada,
                        CategoriaSugerida = sugeridaEntrada,
                        FaturaId = LancamentoFiltro.PareceRecebimentoDePagamento(t.Descricao) ? null : fatura?.Id,
                    });
                    registro.SaldoFinal += t.Valor;
                }
                else
                {
                    string categoriaFinal; string? tipoCustoFinal; bool pendente; var sugerida = false; Guid? regraIdAplicada = null;

                    if (regraCorrespondente is { AcaoTipo: "Categoria" })
                    {
                        categoriaFinal = regraCorrespondente.Categoria ?? string.Empty;
                        pendente = false;
                        regraIdAplicada = regraCorrespondente.Id;
                        categorizadasPorRegra++;
                    }
                    else if (regraCorrespondente is { AcaoTipo: "Transferencia" })
                    {
                        // Fica pendente por ora — a conversão de verdade (Fase 2) só acontece depois
                        // que este registro estiver salvo, e é ela quem marca Categoria/PendenteCategorizacao.
                        categoriaFinal = string.Empty;
                        pendente = true;
                        pendentes++;
                    }
                    else if (historicoCategorias.TryGetValue(("Saida", NormalizarDescricao(t.Descricao)), out var catHistSaida))
                    {
                        categoriaFinal = catHistSaida;
                        sugerida = true;
                        pendente = true;
                        pendentes++;
                    }
                    else
                    {
                        var categoriaDicionario = SugerirCategoriaPorPalavraChave(t.Descricao);
                        categoriaFinal = categoriaDicionario ?? string.Empty;
                        sugerida = categoriaDicionario != null;
                        pendente = true;
                        pendentes++;
                    }

                    // A sugestão/regra devolve um nome de categoria já cadastrado no Plano de Contas —
                    // sem resolver o TipoCusto aqui, o lançamento nunca entraria como custo fixo/
                    // variável no DRE mesmo tendo uma categoria "certa" atribuída.
                    tipoCustoFinal = !string.IsNullOrEmpty(categoriaFinal) && categoriasPorNome.TryGetValue(categoriaFinal, out var tc) ? tc : null;

                    // Item 7 (Bloco 5) + rodada de parcelamentos: cartão formata compra parcelada
                    // como "<comerciante> - Parcela N/M" (ou variações — ver ParcelaDescricaoParser)
                    // no próprio extrato. Resolve/cria o Parcelamento, troca a prevista desta parcela
                    // por real (se havia uma) e gera as previstas que ainda faltam em Contas a Pagar
                    // — elas que fazem a Projeção/Meu Futuro já contarem com as parcelas futuras,
                    // até a fatura real de cada mês chegar e substituir cada uma por vez.
                    var parcelaDetectada = conta.Tipo == "CartaoCredito" ? ParcelaDescricaoParser.TentarExtrair(t.Descricao) : null;
                    Guid? parcelamentoId = null;
                    if (parcelaDetectada != null)
                    {
                        // Bug real em produção: uma falha aqui (ex.: tabela de parcelamento ausente)
                        // derrubava a importação inteira com 500 e não gravava nada. Agora isola numa
                        // savepoint — se falhar, desfaz só o que esta linha tentou gravar de
                        // parcelamento e a compra segue o fluxo normal (sem vínculo), com um aviso.
                        string? savepoint = null;
                        if (transacao != null)
                        {
                            savepoint = $"sp_parcela_{Guid.NewGuid():N}";
                            await transacao.CreateSavepointAsync(savepoint);
                        }
                        try
                        {
                            var parcelamento = await _parcelamentoDeteccaoService.ProcessarParcelaDetectadaAsync(
                                conta, dataVencimentoFatura!.Value, parcelaDetectada.Comerciante, categoriaFinal,
                                parcelaDetectada.Numero, parcelaDetectada.Total, t.Valor);
                            parcelamentoId = parcelamento.Id;

                            var restantes = parcelaDetectada.Total - parcelaDetectada.Numero;
                            parcelamentosDetectados.Add(new ParcelamentoDetectadoResumoDto
                            {
                                ParcelamentoId = parcelamento.Id,
                                Comerciante = parcelaDetectada.Comerciante,
                                NumeroParcela = parcelaDetectada.Numero,
                                TotalParcelas = parcelaDetectada.Total,
                                ParcelasRestantes = restantes,
                                ValorRestante = restantes * t.Valor,
                                Status = parcelamento.Status,
                            });
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex,
                                "Falha ao processar parcelamento da linha '{Descricao}' ({Data}) na conta {ContaId}",
                                t.Descricao, t.Data, contaBancariaId);
                            if (savepoint != null) await transacao!.RollbackToSavepointAsync(savepoint);
                            parcelamentoId = null;
                            avisosParcelamento.Add(
                                $"Não consegui ler o parcelamento de \"{t.Descricao}\" ({t.Data:dd/MM/yyyy}) — a compra foi importada normalmente, sem o vínculo de parcelamento.");
                        }
                    }

                    registro.Saidas.Add(new ItemFinanceiroSaida
                    {
                        Id = itemId,
                        Descricao = t.Descricao,
                        Valor = t.Valor,
                        Categoria = categoriaFinal,
                        Subcategoria = string.Empty,
                        TipoCusto = tipoCustoFinal,
                        FitId = t.FitId,
                        RegraCategorizacaoId = regraIdAplicada,
                        PendenteCategorizacao = pendente,
                        CategoriaSugerida = sugerida,
                        FaturaId = fatura?.Id,
                        ParcelamentoId = parcelamentoId,
                        NumeroParcela = parcelaDetectada?.Numero,
                        TotalParcelas = parcelaDetectada?.Total,
                        DataCompraOriginal = t.DataOriginal,
                    });
                    registro.SaldoFinal -= t.Valor;
                }

                if (regraCorrespondente is { AcaoTipo: "Transferencia" })
                    aConverterEmTransferencia.Add((data, itemId, regraCorrespondente));

                auditoria.Add(new TransacaoImportada
                {
                    Id = Guid.NewGuid(),
                    ContaBancariaId = conta.Id,
                    ClienteId = conta.ClienteId,
                    Data = t.Data,
                    Valor = t.Valor,
                    Descricao = t.Descricao,
                    FitId = t.FitId,
                    Tipo = t.Tipo,
                    Status = "Confirmada",
                    ImportadoEm = DateTime.UtcNow,
                });
            }

            registro.SalvoEm = DateTime.UtcNow;
            registro.AtualizadoEm = DateTime.UtcNow;
            if (novo) await _registroRepo.AdicionarAsync(registro);
            else await _registroRepo.AtualizarAsync(registro);
        }

        // Registros tocados só pela conciliação (a provisória vivia num dia fora do lote de
        // dias que o loop acima processou) ainda não foram persistidos — salva agora.
        foreach (var r in registrosTocadosPorConciliacao)
            await _registroRepo.AtualizarAsync(r);

        // Mesclas que MOVERAM um item manual pra outro dia (registrosTocadosPorMerge) mudaram o efeito
        // da origem e do destino — o reencadeamento abaixo recalcula cada dia pela função única
        // (SaldoEncadeamento, que já conta as baixas sem lançamento), sem precisar de conta à parte.

        // Fonte única de verdade (Money Vision: "saldo não fecha com o extrato") — qualquer mutação
        // acima pode ter deixado a cadeia de Inicio/SaldoFinal da conta desalinhada (inclusive dias
        // futuros já materializados fora do intervalo importado, que o loop principal nunca toca).
        // Sempre reconcilia a conta INTEIRA antes de confirmar a importação, não só quando um merge
        // aconteceu. Passa a lista "registros" já em memória (inclui os dias novos criados neste
        // loop) em vez de reconsultar o repositório — os dias novos já estão nela desde que foram
        // criados, sem precisar de outra ida ao banco.
        await RegistroService.RecalcularContaInteiraAsync(_registroRepo, contaBancariaId, conta.SaldoInicial, registros);

        await _importRepo.AdicionarLoteAsync(auditoria);

        // Regras de Transferência — só agora, com todos os registros do lote já persistidos (o
        // lançamento precisa existir de verdade, com Id salvo, pra ConverterLancamentoAsync achá-lo
        // por conta+data). Sequencial: cada conversão lê e grava o RegistroDiario do dia inteiro.
        foreach (var (data, itemId, regra) in aConverterEmTransferencia)
        {
            try
            {
                await _transferenciaService.ConverterLancamentoAsync(new ConverterLancamentoEmTransferenciaDto
                {
                    ContaId = contaBancariaId,
                    LancamentoId = itemId,
                    Data = data,
                    Tipo = regra.Tipo,
                    ContaContrapartidaId = regra.ContaContrapartidaId!.Value,
                    RegraCategorizacaoId = regra.Id,
                }, usuarioLogadoId, perfil);
                categorizadasPorRegra++;
                pendentes--;
            }
            catch (ApiException)
            {
                // Fica pendente — o usuário categoriza manualmente na tela de Categorizar Lançamentos.
            }
        }

        // Fase 1.2/1.7: depois da deduplicação, roda o motor de sugestão de vínculo no intervalo do
        // próprio arquivo — a tela resume "X contas previstas encontradas: confirmar todas / revisar".
        var totalSugestoesVinculo = 0;
        try
        {
            if (aImportar.Count > 0)
                totalSugestoesVinculo = (await _conciliacaoService.ListarSugestoesAsync(
                    conta.ClienteId, aImportar.Min(t => t.Data), aImportar.Max(t => t.Data), usuarioLogadoId, perfil, contaBancariaId)).Count;
        }
        catch (ApiException)
        {
            // Nunca falha a importação (já persistida) por causa da sugestão — só não resume.
        }

        // Item 5 (Money Vision "pagamento não abate"): se o usuário já pagou esta fatura
        // transferindo pro cartão mas nunca clicou "vincular pagamento", acha e vincula agora que o
        // total final da fatura é conhecido — sem isso "Fatura(s) em aberto" (saldo real, sempre
        // correto) e o valorPago desta fatura específica (0) mostravam números contraditórios.
        if (fatura != null)
        {
            try
            {
                await _faturaCartaoService.AutoVincularPagamentoPorTransferenciaAsync(contaBancariaId, fatura.Id);
            }
            catch (ApiException)
            {
                // Nunca falha a importação (já persistida) por causa do auto-vínculo — só não vincula.
            }
        }

        if (transacao != null) await transacao.CommitAsync();

        var (conciliacao, totalAusentesExcluidos) = await ConcluirConciliacaoAsync(
            conta, parseadas, saldosBanco, opcoesConciliacao, dataFim, usuarioLogadoId, perfil);

        return new ResultadoImportacaoDto
        {
            TotalIgnoradasPeriodoConferido = ignoradasPeriodoConferido,
            LinhasDescartadas = plano.Descartadas,
            Conciliacao = conciliacao,
            TotalAusentesExcluidos = totalAusentesExcluidos,
            TotalImportadas = aImportar.Count - conciliadasTransferencia - totalMescladasComManual - totalDuplicatasEntreArquivosIgnoradas,
            TotalPendentesCategorizacao = pendentes,
            TotalCategorizadasPorRegra = categorizadasPorRegra,
            TotalConciliadasTransferencia = conciliadasTransferencia,
            TotalAmbiguasTransferencia = ambiguasTransferencia,
            TotalEntradas = aImportar.Where(t => t.Tipo == "Entrada").Sum(t => t.Valor),
            TotalSaidas = aImportar.Where(t => t.Tipo == "Saida").Sum(t => t.Valor),
            TotalMescladasComManual = totalMescladasComManual,
            TotalDuplicatasEntreArquivosSinalizadas = totalDuplicatasEntreArquivosSinalizadas,
            TotalDuplicatasEntreArquivosIgnoradas = totalDuplicatasEntreArquivosIgnoradas,
            TotalSugestoesVinculo = totalSugestoesVinculo,
            FaturaId = fatura?.Id,
            ParcelamentosDetectados = parcelamentosDetectados,
            AvisosParcelamento = avisosParcelamento,
        };
    }

    // Money Vision (conciliação automática), depois do lote já gravado — cada passo isolado, nunca
    // desfaz a importação: (1) registra o período que o extrato cobre; (2) exclui os lançamentos que
    // o usuário escolheu na prévia (sumiram do extrato novo); (3) compara o saldo do app no fim do
    // dia do saldo do banco (arquivo ou digitado) e grava o ponto de conciliação — se não bater, NÃO
    // cria ajuste: a tela abre o diagnóstico da diferença.
    private async Task<(DTOs.ConciliacaoSaldo.PontoConciliacaoDto? Conciliacao, int AusentesExcluidos)> ConcluirConciliacaoAsync(
        ContaBancaria conta, List<TransacaoParseada> parseadas, List<SaldoBancoArquivoDto> saldosBanco,
        OpcoesConciliacaoImportacaoDto opcoes, DateOnly? dataFim, Guid usuarioLogadoId, string perfil)
    {
        if (_periodoExtratoRepo != null && parseadas.Count > 0 && conta.Tipo != "CartaoCredito")
        {
            // O saldo do OFX costuma ser de depois da última transação (ex.: DTASOF 07/11, última
            // compra 05/11) — o extrato cobre até lá também, sem lançamento nesses dias.
            var ate = new[] { parseadas.Max(t => t.Data) }.Concat(saldosBanco.Select(s => s.Data)).Max();
            if (dataFim.HasValue && ate > dataFim.Value) ate = dataFim.Value;
            await _periodoExtratoRepo.AdicionarAsync(new PeriodoExtrato
            {
                ClienteId = conta.ClienteId, ContaBancariaId = conta.Id, De = parseadas.Min(t => t.Data), Ate = ate, ImportadoEm = DateTime.UtcNow,
            });
        }

        var ausentesExcluidos = 0;
        if (opcoes.ExcluirAusentes.Count > 0)
        {
            try
            {
                ausentesExcluidos = (await ExcluirLoteAsync(conta.Id, usuarioLogadoId, perfil, new ExcluirLoteDto { Itens = opcoes.ExcluirAusentes })).TotalExcluidos;
            }
            catch (ApiException ex)
            {
                // A importação já está gravada — um item que mudou entre a prévia e o "Importar"
                // não pode derrubar o resultado; o usuário ainda pode excluir pela tela da conta.
                _logger.LogWarning(ex, "Exclusão dos lançamentos ausentes do extrato falhou na conta {ContaId}", conta.Id);
            }
        }

        if (_conciliacaoSaldoService == null || conta.Tipo == "CartaoCredito") return (null, ausentesExcluidos);

        var pontos = saldosBanco.ToList();
        if (opcoes.SaldoBancoInformado.HasValue)
            pontos.Add(new SaldoBancoArquivoDto
            {
                Data = opcoes.DataSaldoBanco ?? parseadas.Max(t => t.Data), Saldo = opcoes.SaldoBancoInformado.Value,
            });

        DTOs.ConciliacaoSaldo.PontoConciliacaoDto? ultimo = null;
        var origem = saldosBanco.Count > 0 && parseadas.Any(t => t.FitId != null) ? "Ofx" : "Planilha";
        foreach (var p in pontos.OrderBy(p => p.Data))
        {
            var ehInformado = opcoes.SaldoBancoInformado.HasValue && p.Saldo == opcoes.SaldoBancoInformado.Value
                && p.Data == (opcoes.DataSaldoBanco ?? parseadas.Max(t => t.Data));
            ultimo = await _conciliacaoSaldoService.RegistrarPontoAsync(conta, p.Data, p.Saldo, ehInformado ? "Informado" : origem);
        }
        return (ultimo, ausentesExcluidos);
    }

    // ── Categorização pendente (lançamentos já reais, só falta a categoria) ──────
    public async Task<List<PendenteCategorizacaoDto>> ListarPendentesCategorizacaoAsync(
        Guid contaBancariaId, Guid usuarioLogadoId, string perfil)
    {
        var conta = await ObterContaComAcesso(contaBancariaId, usuarioLogadoId, perfil);
        var registros = await _registroRepo.ListarPorContaAsync(contaBancariaId);

        var pendentes = registros
            .Where(r => !r.Excluido)
            .OrderBy(r => r.Data)
            .SelectMany(r => r.Entradas
                .Where(e => e.PendenteCategorizacao)
                .Select(e => new PendenteCategorizacaoDto
                {
                    Id = e.Id,
                    Data = r.Data.ToString("yyyy-MM-dd"),
                    Descricao = e.Descricao,
                    Valor = e.Valor,
                    Tipo = "Entrada",
                    Categoria = e.Categoria,
                    CategoriaSugerida = e.CategoriaSugerida,
                })
                .Concat(r.Saidas
                    .Where(s => s.PendenteCategorizacao)
                    .Select(s => new PendenteCategorizacaoDto
                    {
                        Id = s.Id,
                        Data = r.Data.ToString("yyyy-MM-dd"),
                        Descricao = s.Descricao,
                        Valor = s.Valor,
                        Tipo = "Saida",
                        Categoria = string.IsNullOrEmpty(s.Categoria) ? null : s.Categoria,
                        CategoriaSugerida = s.CategoriaSugerida,
                    })))
            .ToList();

        await PreencherSugestoesTransferenciaAsync(conta.ClienteId, contaBancariaId, pendentes);
        return pendentes;
    }

    // Item 3.5: pra cada pendente, procura nas OUTRAS contas ativas do mesmo cliente um único
    // lançamento de sentido oposto com valor/data compatíveis — sugestão de transferência entre
    // contas próprias. Nunca cria nem converte nada; só preenche os campos de sugestão do DTO.
    private async Task PreencherSugestoesTransferenciaAsync(
        Guid clienteId, Guid contaBancariaId, List<PendenteCategorizacaoDto> pendentes)
    {
        if (pendentes.Count == 0) return;

        var outrasContas = ((await _contaRepo.ListarPorClienteAsync(clienteId)) ?? new List<ContaBancaria>())
            .Where(c => c.Ativa && c.Id != contaBancariaId)
            .ToDictionary(c => c.Id, c => c.Nome);
        if (outrasContas.Count == 0) return;

        var itensOutrasContas = ((await _registroRepo.ListarPorClienteAsync(clienteId)) ?? new List<RegistroDiario>())
            .Where(r => !r.Excluido && r.ContaBancariaId.HasValue && outrasContas.ContainsKey(r.ContaBancariaId.Value))
            .SelectMany(AchatarLancamentos)
            .ToList();
        if (itensOutrasContas.Count == 0) return;

        foreach (var p in pendentes)
        {
            var candidato = EncontrarCandidatoTransferencia(p.Tipo, p.Valor, DateOnly.Parse(p.Data), itensOutrasContas);
            if (candidato == null) continue;

            p.SugestaoTransferenciaContaId = candidato.ContaBancariaId;
            p.SugestaoTransferenciaContaNome = outrasContas[candidato.ContaBancariaId];
            p.SugestaoTransferenciaLancamentoId = candidato.Id;
            p.SugestaoTransferenciaData = candidato.Data.ToString("yyyy-MM-dd");
        }
    }

    private sealed record ItemLancamentoPlano(Guid Id, Guid ContaBancariaId, DateOnly Data, string Tipo, decimal Valor, Guid? TransferenciaId);

    private static IEnumerable<ItemLancamentoPlano> AchatarLancamentos(RegistroDiario r) =>
        r.Entradas.Select(e => new ItemLancamentoPlano(e.Id, r.ContaBancariaId!.Value, r.Data, "Entrada", e.Valor, e.TransferenciaId))
            .Concat(r.Saidas.Select(s => new ItemLancamentoPlano(s.Id, r.ContaBancariaId!.Value, r.Data, "Saida", s.Valor, s.TransferenciaId)));

    private static ItemLancamentoPlano? EncontrarCandidatoTransferencia(
        string tipoOrigem, decimal valor, DateOnly data, List<ItemLancamentoPlano> itensOutrasContas)
    {
        var tipoOposto = tipoOrigem == "Entrada" ? "Saida" : "Entrada";
        var candidatos = itensOutrasContas
            .Where(i => i.Tipo == tipoOposto && i.TransferenciaId == null
                && Math.Abs(i.Valor - valor) <= 0.01m
                && Math.Abs(i.Data.DayNumber - data.DayNumber) <= 1)
            .ToList();
        return candidatos.Count == 1 ? candidatos[0] : null;
    }

    public async Task AtualizarCategoriasAsync(
        Guid contaBancariaId, Guid usuarioLogadoId, string perfil, AtualizarCategoriaDto dto)
    {
        var conta = await ObterContaComAcesso(contaBancariaId, usuarioLogadoId, perfil);

        // O TipoCusto (Receita/CustoFixo/CustoVariavel) é resolvido aqui a partir do Plano de
        // Contas, nunca confiado ao payload do cliente — é ele, e não o nome da categoria, que
        // o DRE/Indicadores usam pra classificar o lançamento (ver LancamentoFiltro/MetricasService).
        // Sem isso, categorizar (ou criar categoria nova) marcava o nome certo mas o lançamento
        // continuava sem TipoCusto, "perdendo" a classificação escolhida.
        var categoriasPorNome = (await _categoriaRepo.ListarTodasPorClienteAsync(conta.ClienteId)).ToDictionary(c => c.Nome, c => c.Tipo);

        var porData = dto.Itens
            .Where(i => DateOnly.TryParse(i.Data, out _))
            .GroupBy(i => DateOnly.Parse(i.Data))
            .ToList();

        foreach (var grupo in porData)
        {
            var registro = await _registroRepo.ObterPorContaEDataAsync(contaBancariaId, grupo.Key);
            if (registro == null) continue;

            foreach (var item in grupo)
            {
                var saida = registro.Saidas.FirstOrDefault(s => s.Id == item.Id && !LancamentoFiltro.EhAjusteConciliacao(s.TipoCusto));
                if (saida != null)
                {
                    saida.Categoria = item.Categoria;
                    if (categoriasPorNome.TryGetValue(item.Categoria, out var tipoCustoSaida))
                        saida.TipoCusto = tipoCustoSaida;
                    saida.PendenteCategorizacao = false;
                    saida.CategoriaSugerida = false;
                    continue;
                }

                var entrada = registro.Entradas.FirstOrDefault(e => e.Id == item.Id && !LancamentoFiltro.EhAjusteConciliacao(e.TipoCusto));
                if (entrada == null) continue;
                entrada.Categoria = item.Categoria;
                if (categoriasPorNome.TryGetValue(item.Categoria, out var tipoCustoEntrada))
                    entrada.TipoCusto = tipoCustoEntrada;
                entrada.PendenteCategorizacao = false;
                entrada.CategoriaSugerida = false;
            }

            // Reatribui as listas — Entradas/Saidas são jsonb sem value comparer configurado, então
            // o EF só detecta a mudança se a referência da lista mudar, não se um item dela for só mutado.
            registro.Entradas = new List<ItemFinanceiro>(registro.Entradas);
            registro.Saidas = new List<ItemFinanceiroSaida>(registro.Saidas);
            registro.SalvoEm = DateTime.UtcNow;
            registro.AtualizadoEm = DateTime.UtcNow;
            await _registroRepo.AtualizarAsync(registro);
        }
    }

    public async Task<ExcluirLancamentoResultDto> ExcluirLancamentoAsync(
        Guid contaBancariaId, Guid usuarioLogadoId, string perfil, ExcluirLancamentoDto dto)
    {
        var conta = await ObterContaComAcesso(contaBancariaId, usuarioLogadoId, perfil);
        if (!DateOnly.TryParse(dto.Data, out var data))
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Data inválida.", "data");
        PeriodoConferido.Garantir(conta, data);

        var item = await ExcluirUmLancamentoInternoAsync(conta, dto.Id, data, usuarioLogadoId, perfil)
            ?? throw new ApiException(404, CodigoRetorno.REGISTRO_NAO_ENCONTRADO, "Lançamento não encontrado.");

        // Cascata de saldo nos dias seguintes da mesma conta — faltava aqui (a exclusão só ajustava
        // o SaldoFinal do próprio dia); sem isso, um dia futuro já existente ficava com Inicio
        // baseado num saldo que não existe mais depois da exclusão.
        if (item.RegistroAlterado != null)
        {
            var registrosDaConta = await _registroRepo.ListarPorContaAsync(conta.Id);
            await RegistroService.RecalcularDiasSeguintesAsync(_registroRepo, conta.Id, data, item.RegistroAlterado.SaldoFinal, registrosDaConta);
        }

        return new ExcluirLancamentoResultDto { TransferenciaExcluida = item.TransferenciaExcluida, TituloReaberto = item.TituloReaberto };
    }

    // Money Vision: "excluir em massa" na tela de categorização — mesma lógica de sempre (ponta de
    // transferência exclui as duas pontas, título vinculado reabre, histórico de importação é
    // liberado pra reimportar), só que numa transação só (tudo ou nada) e com a cascata de saldo
    // rodando uma vez por conta afetada no final, não uma vez por item (evita recalcular a mesma
    // cadeia várias vezes seguidas quando o lote tem vários itens na mesma conta/período).
    public async Task<ExcluirLoteResultDto> ExcluirLoteAsync(
        Guid contaBancariaId, Guid usuarioLogadoId, string perfil, ExcluirLoteDto dto)
    {
        var conta = await ObterContaComAcesso(contaBancariaId, usuarioLogadoId, perfil);
        if (dto.Itens == null || dto.Itens.Count == 0)
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Informe ao menos um lançamento.", "itens");

        var datasInvalidas = dto.Itens.Where(i => !DateOnly.TryParse(i.Data, out _)).ToList();
        if (datasInvalidas.Count > 0)
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, "Data inválida.", "data");
        // Tudo ou nada: um item no período conferido barra o lote antes de excluir qualquer um.
        PeriodoConferido.Garantir(conta, dto.Itens.Select(i => DateOnly.Parse(i.Data)));

        await using var transacao = _context.Database.IsRelational()
            ? await _context.Database.BeginTransactionAsync()
            : null;

        var resultado = new ExcluirLoteResultDto();
        // Por conta afetada, todos os RegistroDiario que esta chamada editou diretamente (exclui
        // transferência, que já recalcula sozinha as duas contas dela) — usado só pra achar a data
        // MAIS ANTIGA de cada conta depois, que é de onde a cascata de saldo precisa partir.
        var registrosAlteradosPorConta = new Dictionary<Guid, List<RegistroDiario>>();

        foreach (var itemDto in dto.Itens)
        {
            var data = DateOnly.Parse(itemDto.Data);
            // Falha o lote inteiro (nunca ignora silenciosamente) se algum id não existir NESTA
            // conta — é o que garante que um id de outro cliente nunca é aceito aqui: lançamentos
            // só são resolvidos dentro do RegistroDiario desta conta, nunca por busca global.
            var item = await ExcluirUmLancamentoInternoAsync(conta, itemDto.Id, data, usuarioLogadoId, perfil)
                ?? throw new ApiException(404, CodigoRetorno.REGISTRO_NAO_ENCONTRADO,
                    $"Lançamento {itemDto.Id} não encontrado nesta conta na data informada.", "itens");

            resultado.TotalExcluidos++;
            if (item.TransferenciaExcluida) resultado.TransferenciasExcluidas++;
            if (item.TituloReaberto != null) resultado.TitulosReabertos.Add(item.TituloReaberto);
            if (item.RegistroAlterado != null)
            {
                var contaId = item.RegistroAlterado.ContaBancariaId!.Value;
                if (!registrosAlteradosPorConta.TryGetValue(contaId, out var lista))
                    registrosAlteradosPorConta[contaId] = lista = new List<RegistroDiario>();
                lista.Add(item.RegistroAlterado);
            }
        }

        foreach (var (contaId, alterados) in registrosAlteradosPorConta)
        {
            var maisAntigo = alterados.OrderBy(r => r.Data).First();
            var registrosDaConta = await _registroRepo.ListarPorContaAsync(contaId);
            await RegistroService.RecalcularDiasSeguintesAsync(_registroRepo, contaId, maisAntigo.Data, maisAntigo.SaldoFinal, registrosDaConta);
        }

        if (transacao != null) await transacao.CommitAsync();

        resultado.ContasRecalculadas = registrosAlteradosPorConta.Keys.ToList();
        return resultado;
    }

    private sealed record ItemExcluidoInterno(bool TransferenciaExcluida, string? TituloReaberto, RegistroDiario? RegistroAlterado);

    // Núcleo compartilhado entre ExcluirLancamentoAsync e ExcluirLoteAsync — null quando o item não
    // existe nesta conta/data (quem chama decide se isso falha a operação inteira ou só esse item).
    private async Task<ItemExcluidoInterno?> ExcluirUmLancamentoInternoAsync(
        ContaBancaria conta, Guid itemId, DateOnly data, Guid usuarioLogadoId, string perfil)
    {
        var registro = await _registroRepo.ObterPorContaEDataAsync(conta.Id, data);
        if (registro == null) return null;

        var saida = registro.Saidas.FirstOrDefault(s => s.Id == itemId);
        var entrada = saida == null ? registro.Entradas.FirstOrDefault(e => e.Id == itemId) : null;
        if (saida == null && entrada == null) return null;

        // Ponta de Transferência: as duas pontas são o mesmo evento financeiro — excluir só uma
        // deixaria a outra órfã, então delega pro TransferenciaService excluir as duas juntas (que
        // já recalcula a cascata de saldo nas duas contas sozinho).
        var transferenciaId = saida?.TransferenciaId ?? entrada?.TransferenciaId;
        if (transferenciaId.HasValue)
        {
            await _transferenciaService.ExcluirAsync(transferenciaId.Value, usuarioLogadoId, perfil);
            return new ItemExcluidoInterno(true, null, null);
        }

        // Money Vision ("Pagar fatura criou entrada no cartão sem saída"): pagamento de fatura também
        // são dois lados de um evento só. Linha do extrato fica (só perde o vínculo) e segue a
        // exclusão normal abaixo; lado criado pelo app sai junto com o outro.
        var pagamentoFaturaId = saida?.PagamentoFaturaId ?? entrada?.PagamentoFaturaId;
        if (pagamentoFaturaId.HasValue && await _faturaCartaoService.ExcluirPagamentoAsync(pagamentoFaturaId.Value, usuarioLogadoId, perfil))
            return await ExcluirUmLancamentoInternoAsync(conta, itemId, data, usuarioLogadoId, perfil)
                ?? new ItemExcluidoInterno(false, null, null);

        // Reabre qualquer título (em qualquer conta do cliente) cuja baixa foi vinculada a este
        // lançamento, em vez de gerar um lançamento novo — ver RegistroService/ContaProvisionada.
        string? tituloReaberto = null;
        foreach (var r in await _registroRepo.ListarPorClienteAsync(conta.ClienteId))
        {
            var pendenciaReceber = r.ContasReceber.FirstOrDefault(p => p.LancamentoVinculadoId == itemId);
            var pendenciaPagar = r.ContasPagar.FirstOrDefault(p => p.LancamentoVinculadoId == itemId);
            if (pendenciaReceber == null && pendenciaPagar == null) continue;

            if (pendenciaReceber != null)
            {
                tituloReaberto = pendenciaReceber.Descricao;
                pendenciaReceber.Pago = false;
                pendenciaReceber.DataBaixa = null;
                pendenciaReceber.LancamentoVinculadoId = null;
                r.ContasReceber = new List<ContaProvisionada>(r.ContasReceber);
            }
            if (pendenciaPagar != null)
            {
                tituloReaberto = pendenciaPagar.Descricao;
                pendenciaPagar.Pago = false;
                pendenciaPagar.DataBaixa = null;
                pendenciaPagar.LancamentoVinculadoId = null;
                r.ContasPagar = new List<ContaProvisionada>(r.ContasPagar);
            }
            r.SalvoEm = DateTime.UtcNow;
            await _registroRepo.AtualizarAsync(r);
        }

        // Excluir o lançamento libera a reimportação do mesmo arquivo (ver CasarComRazao)
        // — não marca mais nada como "Ignorada" no histórico de importação pra bloquear isso depois.
        if (saida != null)
        {
            registro.Saidas = registro.Saidas.Where(s => s.Id != itemId).ToList();
            registro.SaldoFinal += saida.Valor;
            await MarcarIgnoradaSeImportadaAsync(conta.Id, data, "Saida", saida.Valor, saida.Descricao, saida.FitId);
        }
        else
        {
            registro.Entradas = registro.Entradas.Where(e => e.Id != itemId).ToList();
            registro.SaldoFinal -= entrada!.Valor;
            await MarcarIgnoradaSeImportadaAsync(conta.Id, data, "Entrada", entrada.Valor, entrada.Descricao, entrada.FitId);
        }

        registro.SalvoEm = DateTime.UtcNow;
        registro.AtualizadoEm = DateTime.UtcNow;
        await _registroRepo.AtualizarAsync(registro);

        return new ItemExcluidoInterno(false, tituloReaberto, registro);
    }

    // Só mantém o registro em TransacaoImportada marcado como histórico — "Ignorada" aqui é
    // puramente informativo (auditoria/suporte: "essa linha foi importada e depois excluída pelo
    // usuário"), nunca mais lido por CasarComRazao pra bloquear reimportação (era isso
    // que deixava a exclusão de um lançamento importado errado — ex.: com o sinal trocado —
    // irreversível: tentar importar o arquivo certo de novo ficava bloqueado pra sempre).
    private async Task MarcarIgnoradaSeImportadaAsync(
        Guid contaBancariaId, DateOnly data, string tipo, decimal valor, string descricao, string? fitId)
    {
        var candidatas = (await _importRepo.ListarPorContaAsync(contaBancariaId))
            .Where(t => t.Data == data && t.Tipo == tipo && t.Status != "Ignorada");

        var alvo = fitId != null
            ? candidatas.FirstOrDefault(t => t.FitId == fitId)
            : candidatas.FirstOrDefault(t => t.FitId == null
                && Math.Round(t.Valor, 2) == Math.Round(valor, 2)
                && NormalizarDescricao(t.Descricao) == NormalizarDescricao(descricao));

        if (alvo == null) return;
        alvo.Status = "Ignorada";
        await _importRepo.AtualizarAsync(alvo);
    }

    // ── Conciliação com contrapartida provisória de Transferência (bug: Pix duplicado) ──────────
    // Ver TransferenciaService.ConverterLancamentoAsync (cria a provisória) e Models/ItemFinanceiro.
    private sealed record ProvisoriaCandidata(RegistroDiario Registro, string Tipo, Guid ItemId, decimal Valor);

    private static List<ProvisoriaCandidata> ColetarProvisorias(List<RegistroDiario> registros)
    {
        var lista = new List<ProvisoriaCandidata>();
        foreach (var r in registros)
        {
            lista.AddRange(r.Entradas.Where(e => e.Provisoria).Select(e => new ProvisoriaCandidata(r, "Entrada", e.Id, e.Valor)));
            lista.AddRange(r.Saidas.Where(s => s.Provisoria).Select(s => new ProvisoriaCandidata(r, "Saida", s.Id, s.Valor)));
        }
        return lista;
    }

    private static void ReconciliarProvisoria(ProvisoriaCandidata candidata, TransacaoParseada t)
    {
        if (candidata.Tipo == "Entrada")
        {
            var item = candidata.Registro.Entradas.First(e => e.Id == candidata.ItemId);
            item.Descricao = t.Descricao;
            item.FitId = t.FitId;
            item.Provisoria = false;
            candidata.Registro.Entradas = new List<ItemFinanceiro>(candidata.Registro.Entradas);
        }
        else
        {
            var item = candidata.Registro.Saidas.First(s => s.Id == candidata.ItemId);
            item.Descricao = t.Descricao;
            item.FitId = t.FitId;
            item.Provisoria = false;
            candidata.Registro.Saidas = new List<ItemFinanceiroSaida>(candidata.Registro.Saidas);
        }
        candidata.Registro.SalvoEm = DateTime.UtcNow;
    }

    // Conta dias úteis (seg-sex, sem calendário de feriados) estritamente ENTRE as duas datas —
    // aproximação razoável de "±2 dias úteis" sem precisar de uma tabela de feriados no sistema.
    private static int DiferencaDiasUteis(DateOnly a, DateOnly b)
    {
        if (a == b) return 0;
        var (inicio, fim) = a < b ? (a, b) : (b, a);
        var dias = 0;
        for (var d = inicio.AddDays(1); d < fim; d = d.AddDays(1))
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) dias++;
        return dias;
    }

    // ── Sugestão de categoria por palavra-chave (item 3.4) ──────────────────────
    // Dicionário simples e estático (palavra-chave → categoria já existente em /api/categorias).
    // Ordem importa: a primeira palavra que casar decide — por isso marcas específicas (Claro,
    // Netflix...) vêm ANTES das palavras genéricas (ex.: "internet") que também apareceriam na
    // mesma descrição. Desde o item 3.4, isso NUNCA confirma a categoria sozinho — vira uma
    // sugestão (CategoriaSugerida=true, ainda PendenteCategorizacao=true) que o usuário confirma;
    // só uma regra que o próprio cliente criou confirma automaticamente.
    private static readonly (string Palavra, string Categoria)[] SugestoesPorPalavraChave =
    {
        ("uber", "Frete e entrega"),
        ("99app", "Frete e entrega"),
        ("99 tecnologia", "Frete e entrega"),
        ("nupay uber", "Frete e entrega"),
        ("ifood", "Refeição"),
        ("ifd", "Refeição"),
        ("restaurante", "Refeição"),
        ("padaria", "Refeição"),
        ("lanchonete", "Refeição"),
        ("netflix", "Telefone e Internet"),
        ("spotify", "Telefone e Internet"),
        ("claro", "Telefone e Internet"),
        ("vivo", "Telefone e Internet"),
        ("tim ", "Telefone e Internet"),
        ("rendimento", "Rendimentos"),
        ("aplicação rdb", "Transferência"),
        ("aplicacao rdb", "Transferência"),
        ("aplicação cdb", "Transferência"),
        ("aplicacao cdb", "Transferência"),
        ("resgate rdb", "Transferência"),
        ("resgate cdb", "Transferência"),
        // Money Vision — Bloco 4, item 2 da Parte 2: aplicação/resgate em "caixinhas" (contas
        // digitais de reserva) e resgate genérico — mesma ideia das linhas de RDB/CDB acima, só
        // com os nomes populares que os bancos usam pra isso.
        ("caixinha", "Transferência"),
        ("porquinho", "Transferência"),
        ("guardar dinheiro", "Transferência"),
        ("resgate", "Transferência"),
        ("posto", "Manutenção"),
        ("combust", "Manutenção"),
        ("gasolina", "Manutenção"),
        ("etanol", "Manutenção"),
        ("assai", "Insumos/Mercadoria"),
        ("covabra", "Insumos/Mercadoria"),
        ("savegnago", "Insumos/Mercadoria"),
        ("mercado", "Insumos/Mercadoria"),
        ("supermercado", "Insumos/Mercadoria"),
        ("atacad", "Insumos/Mercadoria"),
        ("farmacia", "Benefícios"),
        ("farmácia", "Benefícios"),
        ("drogaria", "Benefícios"),
        ("aluguel", "Aluguel"),
        ("energia", "Energia/Água/Internet"),
        ("eletrica", "Energia/Água/Internet"),
        ("agua", "Energia/Água/Internet"),
        ("internet", "Energia/Água/Internet"),
        ("telefonia", "Energia/Água/Internet"),
        ("salario", "Salários/Folha"),
        ("salário", "Salários/Folha"),
        ("folha de pagamento", "Salários/Folha"),
        ("simples nacional", "Simples/DAS"),
        ("das ", "Simples/DAS"),
        ("tarifa", "Tarifas bancárias"),
        ("juros", "Juros"),
        ("seguro", "Seguros"),
        ("publicidade", "Mídia paga"),
        ("ads", "Mídia paga"),
        ("papelaria", "Material de Escritório"),
        ("escritorio", "Material de Escritório"),
    };

    private static string? SugerirCategoriaPorPalavraChave(string descricao)
    {
        if (string.IsNullOrWhiteSpace(descricao))
            return null;

        var descNormalizada = descricao.ToLowerInvariant();
        foreach (var (palavra, categoria) in SugestoesPorPalavraChave)
            if (descNormalizada.Contains(palavra))
                return categoria;

        return null;
    }

    // Item 3.4: descrição normalizada (mesma função usada no resto da dedup) já categorizada pelo
    // cliente (PendenteCategorizacao=false) pelo menos 2 vezes com a MESMA categoria — sinal mais
    // forte que uma palavra-chave genérica do dicionário, mas ainda uma sugestão, não confirma só.
    private static Dictionary<(string Tipo, string Descricao), string> ConstruirHistoricoCategorias(List<RegistroDiario> registros)
    {
        var contagem = new Dictionary<(string Tipo, string Descricao, string Categoria), int>();
        foreach (var r in registros)
        {
            foreach (var e in r.Entradas.Where(e => !e.PendenteCategorizacao && !string.IsNullOrWhiteSpace(e.Categoria)))
            {
                var chave = ("Entrada", NormalizarDescricao(e.Descricao), e.Categoria!);
                contagem[chave] = contagem.GetValueOrDefault(chave) + 1;
            }
            foreach (var s in r.Saidas.Where(s => !s.PendenteCategorizacao && !string.IsNullOrWhiteSpace(s.Categoria)))
            {
                var chave = ("Saida", NormalizarDescricao(s.Descricao), s.Categoria);
                contagem[chave] = contagem.GetValueOrDefault(chave) + 1;
            }
        }

        return contagem
            .Where(kv => kv.Value >= 2)
            .GroupBy(kv => (kv.Key.Tipo, kv.Key.Descricao))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(kv => kv.Value).First().Key.Categoria);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────
    private async Task<ContaBancaria> ObterContaComAcesso(Guid contaBancariaId, Guid usuarioId, string perfil)
    {
        var conta = await _contaRepo.ObterPorIdAsync(contaBancariaId)
            ?? throw new ApiException(404, CodigoRetorno.REGISTRO_NAO_ENCONTRADO, "Conta bancária não encontrada.");
        if (perfil == "cliente" && usuarioId != conta.ClienteId)
            throw new ApiException(403, CodigoRetorno.ACESSO_NEGADO, "Acesso negado.");
        return conta;
    }

    private static List<TransacaoParseada> ParsearArquivoValidando(IFormFile arquivo) => ParsearArquivoValidando(arquivo, out _);

    // saldosBanco: saldo que o próprio arquivo informa — OFX <LEDGERBAL> (um só), ou a coluna
    // "Saldo" da planilha (o da última linha de cada dia, respeitando se o arquivo vem do mais
    // antigo pro mais novo ou ao contrário).
    private static List<TransacaoParseada> ParsearArquivoValidando(IFormFile arquivo, out List<SaldoBancoArquivoDto> saldosBanco)
    {
        var ext = Path.GetExtension(arquivo.FileName).ToLowerInvariant();
        if (ext is not ".ofx" and not ".csv" and not ".xlsx")
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS,
                "Formato inválido. Envie um arquivo .ofx, .csv ou .xlsx.");

        List<TransacaoParseada> parseadas;
        saldosBanco = new List<SaldoBancoArquivoDto>();
        using (var stream = arquivo.OpenReadStream())
        {
            try
            {
                if (ext == ".ofx")
                {
                    var (transacoes, saldo) = OfxParser.ParseComSaldo(stream);
                    parseadas = transacoes.Select((t, i) => new TransacaoParseada(i, t.Data, t.Valor, t.Descricao, t.Tipo, t.FitId)).ToList();
                    if (saldo != null) saldosBanco.Add(new SaldoBancoArquivoDto { Data = saldo.Data, Saldo = saldo.Saldo });
                }
                else
                {
                    var linhas = ext == ".xlsx" ? XlsxParser.Parse(stream) : CsvParser.Parse(stream);
                    parseadas = linhas.Select((t, i) => new TransacaoParseada(i, t.Data, t.Valor, t.Descricao, t.Tipo, null)).ToList();
                    saldosBanco = SaldosDaPlanilha(linhas);
                }
            }
            catch (InvalidOperationException ex)
            {
                throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS, ex.Message);
            }
        }

        if (parseadas.Count == 0)
            throw new ApiException(400, CodigoRetorno.DADOS_INVALIDOS,
                "Nenhuma transação encontrada no arquivo. Verifique o formato.");

        return parseadas;
    }

    private static List<SaldoBancoArquivoDto> SaldosDaPlanilha(List<TransacaoCsv> linhas)
    {
        var comSaldo = linhas.Where(l => l.Saldo.HasValue).ToList();
        if (comSaldo.Count == 0) return new List<SaldoBancoArquivoDto>();
        var crescente = comSaldo[0].Data <= comSaldo[^1].Data;
        return comSaldo
            .GroupBy(l => l.Data)
            .Select(g => new SaldoBancoArquivoDto { Data = g.Key, Saldo = (crescente ? g.Last() : g.First()).Saldo!.Value })
            .OrderBy(s => s.Data)
            .ToList();
    }

    // "Já importada" é decidido SÓ contra o LANÇAMENTO REAL (Entradas/Saidas dos registros não
    // excluídos) — nunca contra um histórico à parte (TransacaoImportada é só auditoria, nunca
    // trava reimportação). Antes existia um terceiro bloco que também bloqueava contra o histórico
    // de transações marcadas "Ignorada" em ExcluirLancamentoAsync — só que isso tornava a exclusão
    // de um lançamento importado irreversível pra fins de reimportação (nada nunca tirava o status
    // "Ignorada" de volta): excluir um lançamento errado (ex.: importado com o sinal trocado) e
    // tentar importar o arquivo certo de novo ficava bloqueado pra sempre. Removido — se o usuário
    // excluiu o lançamento, ele não existe mais no razão, e os dois blocos abaixo já bastam pra
    // decidir isso sozinhos.
    //
    // OFX: mesmo FITID já presente num lançamento real (identificador único — não precisa de mais nada).
    //
    // CSV/XLSX (sem FITID): heurística de data + valor + descrição — mas por CONTAGEM de
    // ocorrências, não por simples existência. Duas transações legítimas idênticas no mesmo dia
    // (duas consultas de mesmo valor, dois Pix iguais) só viram duplicata até o limite de quantas
    // JÁ EXISTEM de fato no razão da conta; a partir daí, ocorrências extras no arquivo entram
    // como novas transações. Um `.Any()` simples (o que existia antes) marcaria a segunda
    // ocorrência legítima como duplicata só por ela parecer com a primeira — a diferença de
    // quantidade (multiset) é o que resolve isso sem precisar perguntar nada ao usuário.
    // JaImportadas: índices do arquivo que já existem no razão. ItensCasados: Ids dos lançamentos do
    // razão que alguma linha do arquivo "reivindicou" — o que sobra de importado dentro do período
    // do arquivo é o que sumiu do extrato novo (ver AusentesNoArquivo).
    //
    // Money Vision ("período sobreposto"): linha OFX com FITID que não existe mais no razão ainda
    // casa por data + valor + descrição contra lançamentos que também vieram de OFX (o banco pode
    // renumerar o FITID entre um extrato parcial e o do mês inteiro) — nunca contra um manual sem
    // FITID, que continua indo pro fluxo de "mesclar com manual" (IdentificarCandidatosDuplicata).
    //
    // Money Vision ("CSV depois OFX do mesmo período"): linha que veio de planilha (sem FITID, mas
    // registrada na auditoria de importação) também é "de extrato" — a linha OFX casa com ela, por
    // contagem, primeiro pela chave completa e depois só por data + sentido + valor (o CSV e o OFX
    // do mesmo banco descrevem a mesma transação com textos diferentes). 2 iguais no arquivo e 2 no
    // app → importa 0; 1 no app → importa 1. Lançamento digitado à mão nunca entra aqui.
    private static (HashSet<int> JaImportadas, HashSet<Guid> ItensCasados) CasarComRazao(
        List<TransacaoParseada> parseadas, List<RegistroDiario> registrosAtivos, List<TransacaoImportada> historico)
    {
        var (jaImportadas, casados, _) = CasarComRazaoDetalhado(parseadas, registrosAtivos, historico);
        return (jaImportadas, casados);
    }

    // Casamento devolve também qual lançamento reivindicou cada linha (índice → item), pra a tela
    // dizer "duplicata de X" em vez de uma mensagem genérica.
    private static (HashSet<int> JaImportadas, HashSet<Guid> ItensCasados, Dictionary<int, Guid> Casamento) CasarComRazaoDetalhado(
        List<TransacaoParseada> parseadas, List<RegistroDiario> registrosAtivos, List<TransacaoImportada> historico)
    {
        var jaImportadas = new HashSet<int>();
        var casados = new HashSet<Guid>();
        var casamento = new Dictionary<int, Guid>();
        // Data = data da linha no arquivo (compra), DataGravada = dia onde o item está.
        var itens = registrosAtivos
            .SelectMany(r => r.Entradas.Select(e => (Data: r.Data, Tipo: "Entrada", e.Id, e.Valor, e.Descricao, e.FitId, DataGravada: r.Data))
                .Concat(r.Saidas.Select(s => (Data: s.DataCompraOriginal ?? r.Data, Tipo: "Saida", s.Id, s.Valor, s.Descricao, s.FitId, DataGravada: r.Data))))
            .ToList();
        var deArquivoSemFitId = IdentificarItensDeArquivoSemFitId(itens.Where(i => i.FitId == null).Select(i => (i.DataGravada, i.Tipo, i.Id, i.Valor, i.Descricao)), historico);

        var porFitId = itens.Where(i => i.FitId != null).GroupBy(i => (i.Tipo, i.FitId!)).ToDictionary(g => g.Key, g => g.Select(i => i.Id).ToList());
        foreach (var t in parseadas.Where(t => t.FitId != null))
        {
            if (!porFitId.TryGetValue((t.Tipo, t.FitId!), out var ids)) continue;
            jaImportadas.Add(t.Indice);
            casamento[t.Indice] = ids[0];
            foreach (var id in ids) casados.Add(id);
        }

        // Por CONTAGEM de ocorrências, não por existência: duas transações legítimas idênticas no
        // mesmo dia (dois Pix iguais, dois Ubers) só viram duplicata até o limite de quantas já
        // existem no razão; a partir daí, as extras do arquivo entram como novas.
        Dictionary<TChave, Queue<Guid>> Fila<TChave>(
            Func<(DateOnly Data, string Tipo, Guid Id, decimal Valor, string Descricao, string? FitId, DateOnly DataGravada), bool> filtro,
            Func<(DateOnly Data, string Tipo, Guid Id, decimal Valor, string Descricao, string? FitId, DateOnly DataGravada), TChave> chave) where TChave : notnull =>
            itens.Where(i => !casados.Contains(i.Id) && filtro(i))
                .GroupBy(chave)
                .ToDictionary(g => g.Key, g => new Queue<Guid>(g.Select(i => i.Id)));
        // As filas apontam pros mesmos lançamentos — um já casado por outra fila é pulado.
        bool Reivindicar<TChave>(Dictionary<TChave, Queue<Guid>> fila, TChave chave, TransacaoParseada t) where TChave : notnull
        {
            if (!fila.TryGetValue(chave, out var ids)) return false;
            while (ids.Count > 0)
            {
                var id = ids.Dequeue();
                if (!casados.Add(id)) continue;
                jaImportadas.Add(t.Indice);
                casamento[t.Indice] = id;
                return true;
            }
            return false;
        }

        var todos = Fila(_ => true, i => ChaveOcorrencia(i.Data, i.Tipo, i.Valor, i.Descricao));
        var deExtrato = Fila(i => i.FitId != null || deArquivoSemFitId.Contains(i.Id), i => ChaveOcorrencia(i.Data, i.Tipo, i.Valor, i.Descricao));
        var deArquivoPorValor = Fila(i => deArquivoSemFitId.Contains(i.Id), i => (i.Data, i.Tipo, Math.Round(i.Valor, 2)));

        foreach (var t in parseadas.Where(t => !jaImportadas.Contains(t.Indice)))
            Reivindicar(t.FitId == null ? todos : deExtrato, ChaveOcorrencia(t.DataArquivo, t.Tipo, t.Valor, t.Descricao), t);
        foreach (var t in parseadas.Where(t => t.FitId != null && !jaImportadas.Contains(t.Indice)))
            Reivindicar(deArquivoPorValor, (t.DataArquivo, t.Tipo, Math.Round(t.Valor, 2)), t);

        return (jaImportadas, casados, casamento);
    }

    // Lançamentos sem FITID que vieram de planilha: cada linha da auditoria (não ignorada) "cobre"
    // um lançamento com a mesma chave — por contagem, o excedente é digitado à mão.
    private static HashSet<Guid> IdentificarItensDeArquivoSemFitId(
        IEnumerable<(DateOnly Data, string Tipo, Guid Id, decimal Valor, string Descricao)> itensSemFitId, List<TransacaoImportada> historico)
    {
        var restante = historico.Where(t => t.FitId == null && t.Status != "Ignorada")
            .GroupBy(t => ChaveOcorrencia(t.Data, t.Tipo, t.Valor, t.Descricao))
            .ToDictionary(g => g.Key, g => g.Count());
        var resultado = new HashSet<Guid>();
        foreach (var i in itensSemFitId)
        {
            var chave = ChaveOcorrencia(i.Data, i.Tipo, i.Valor, i.Descricao);
            if (!restante.TryGetValue(chave, out var qtd) || qtd == 0) continue;
            restante[chave] = qtd - 1;
            resultado.Add(i.Id);
        }
        return resultado;
    }

    // Lançamentos que vieram de extrato (FITID, ou linha de planilha registrada na auditoria) dentro
    // do período do arquivo e que nenhuma linha do arquivo novo reivindicou — podem ter sido
    // estornados no banco ou estar duplicados no app. Só conta corrente/caixa: fatura de cartão
    // tem compras de faturas diferentes misturadas no mesmo período de datas.
    private static List<DTOs.ConciliacaoSaldo.LinhaDiagnosticoDto> AusentesNoArquivo(
        ContaBancaria conta, List<TransacaoParseada> parseadas, List<RegistroDiario> registrosAtivos,
        HashSet<Guid> casados, HashSet<(DateOnly, string, decimal, string)> chavesImportadasAntes)
    {
        if (conta.Tipo == "CartaoCredito" || parseadas.Count == 0) return new();
        var de = parseadas.Min(t => t.Data);
        var ate = parseadas.Max(t => t.Data);

        return registrosAtivos.Where(r => r.Data >= de && r.Data <= ate)
            .SelectMany(r => r.Entradas.Where(e => !e.Provisoria && !LancamentoFiltro.EhAjusteConciliacao(e.TipoCusto))
                    .Select(e => (r.Data, Tipo: "Entrada", e.Id, Valor: e.Valor, e.Descricao, e.FitId, e.Categoria))
                .Concat(r.Saidas.Where(s => !s.Provisoria && !LancamentoFiltro.EhAjusteConciliacao(s.TipoCusto))
                    .Select(s => (r.Data, Tipo: "Saida", s.Id, Valor: s.Valor, s.Descricao, s.FitId, s.Categoria))))
            .Where(i => !casados.Contains(i.Id)
                && (i.FitId != null || chavesImportadasAntes.Contains(ChaveOcorrencia(i.Data, i.Tipo, i.Valor, i.Descricao))))
            .Select(i => new DTOs.ConciliacaoSaldo.LinhaDiagnosticoDto
            {
                Id = i.Id, Data = i.Data, Descricao = i.Descricao, Categoria = i.Categoria,
                Valor = i.Tipo == "Saida" ? -i.Valor : i.Valor,
                EfeitoSeCorrigir = i.Tipo == "Saida" ? i.Valor : -i.Valor,
            })
            .OrderBy(l => l.Data)
            .ToList();
    }

    private static CoberturaImportacaoDto CalcularCobertura(List<TransacaoParseada> parseadas, SortedSet<DateOnly> diasComExtratoAntes)
    {
        var de = parseadas.Min(t => t.Data);
        var ate = parseadas.Max(t => t.Data);
        var jaHavia = diasComExtratoAntes.GetViewBetween(de, ate);
        var novos = Enumerable.Range(0, ate.DayNumber - de.DayNumber + 1).Select(de.AddDays).Where(d => !jaHavia.Contains(d)).ToList();
        return new CoberturaImportacaoDto
        {
            ArquivoDe = de, ArquivoAte = ate,
            JaHaviaDe = jaHavia.Count > 0 ? jaHavia.Min : null, JaHaviaAte = jaHavia.Count > 0 ? jaHavia.Max : null,
            NovosDiasDe = novos.Count > 0 ? novos[0] : null, NovosDiasAte = novos.Count > 0 ? novos[^1] : null,
            QuantidadeDiasNovos = novos.Count,
        };
    }

    private static void IncrementarOcorrencia(
        Dictionary<(DateOnly, string, decimal, string), int> mapa, DateOnly data, string tipo, decimal valor, string descricao)
    {
        var chave = ChaveOcorrencia(data, tipo, valor, descricao);
        mapa[chave] = mapa.GetValueOrDefault(chave) + 1;
    }

    // Arredondar o valor pra 2 casas equivale à antiga tolerância de ±0,01 usada na comparação
    // (valores monetários já vêm nessa precisão) — e permite usar a tupla como chave de dicionário.
    private static (DateOnly, string, decimal, string) ChaveOcorrencia(DateOnly data, string tipo, decimal valor, string descricao) =>
        (data, tipo, Math.Round(valor, 2), NormalizarDescricao(descricao));

    private static string NormalizarDescricao(string descricao)
    {
        var upper = descricao.ToUpperInvariant();
        return upper.Length >= 20 ? upper[..20] : upper;
    }
}
