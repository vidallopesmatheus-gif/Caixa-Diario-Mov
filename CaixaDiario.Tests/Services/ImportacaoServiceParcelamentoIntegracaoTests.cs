using System.Text;
using CaixaDiario.API.Data;
using CaixaDiario.API.Models;
using CaixaDiario.API.Repositories;
using CaixaDiario.API.Repositories.Interfaces;
using CaixaDiario.API.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CaixaDiario.Tests.Services;

// Bug real em produção: a migração da tabela "parcelamentos" não tinha sido aplicada, e qualquer
// linha com parcela detectada derrubava a importação inteira com 500 (os testes de ImportacaoService
// sempre mockam IParcelamentoDeteccaoService, e os de ParcelamentoDeteccaoService sempre mockam os
// repositórios — nenhum dos dois exercitava a integração real entre o serviço e o EF). Esta classe
// fecha esse buraco: ImportacaoService real + ParcelamentoDeteccaoService real + repositórios reais
// (EF InMemory) juntos.
public class ImportacaoServiceParcelamentoIntegracaoTests
{
    private static IFormFile CriarArquivoTexto(string nome, string conteudo)
    {
        var bytes = Encoding.Latin1.GetBytes(conteudo);
        var stream = new MemoryStream(bytes);
        var mock = new Mock<IFormFile>();
        mock.Setup(f => f.FileName).Returns(nome);
        mock.Setup(f => f.OpenReadStream()).Returns(stream);
        mock.Setup(f => f.Length).Returns(bytes.Length);
        return mock.Object;
    }

    private static ContaBancaria CriarCartao(Guid contaId, Guid clienteId) => new()
    {
        Id = contaId, ClienteId = clienteId, Nome = "Cartões", Tipo = "CartaoCredito",
        SaldoInicial = 0m, Ativa = true, DataCriacao = DateTime.UtcNow,
    };

    private static ImportacaoService CriarSut(
        AppDbContext context, IRegistroRepository registroRepo, IFaturaRepository faturaRepo,
        ContaBancaria conta, IParcelamentoDeteccaoService parcelamentoDeteccaoService)
    {
        var contaRepoMock = new Mock<IContaBancariaRepository>();
        contaRepoMock.Setup(r => r.ObterPorIdAsync(conta.Id)).ReturnsAsync(conta);
        var importRepoMock = new Mock<ITransacaoImportadaRepository>();
        importRepoMock.Setup(r => r.ListarPorContaAsync(It.IsAny<Guid>())).ReturnsAsync(new List<TransacaoImportada>());
        var categoriaRepoMock = new Mock<ICategoriaRepository>();
        categoriaRepoMock.Setup(r => r.ListarTodasPorClienteAsync(It.IsAny<Guid>())).ReturnsAsync(new List<Categoria>());
        var regraRepoMock = new Mock<IRegraCategorizacaoRepository>();
        regraRepoMock.Setup(r => r.ListarAtivasPorContaAsync(It.IsAny<Guid>())).ReturnsAsync(new List<RegraCategorizacao>());
        var transferenciaServiceMock = new Mock<ITransferenciaService>();
        var conciliacaoServiceMock = new Mock<IConciliacaoService>();
        conciliacaoServiceMock.Setup(s => s.ListarSugestoesAsync(
            It.IsAny<Guid>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Guid?>()))
            .ReturnsAsync(new List<CaixaDiario.API.DTOs.Conciliacao.SugestaoVinculoDto>());
        var faturaCartaoServiceMock = new Mock<IFaturaCartaoService>();
        faturaCartaoServiceMock.Setup(s => s.AutoVincularPagamentoPorTransferenciaAsync(It.IsAny<Guid>(), It.IsAny<Guid>()))
            .ReturnsAsync(false);

        return new ImportacaoService(
            contaRepoMock.Object, importRepoMock.Object, registroRepo, categoriaRepoMock.Object,
            regraRepoMock.Object, transferenciaServiceMock.Object, conciliacaoServiceMock.Object,
            faturaRepo, parcelamentoDeteccaoService, context, NullLogger<ImportacaoService>.Instance, faturaCartaoServiceMock.Object);
    }

    [Fact]
    public async Task ImportarArquivoAsync_UltimaParcelaComRepositoriosReais_NaoLancaEGravaNormal()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var context = new AppDbContext(options);
        var registroRepo = new RegistroRepository(context);
        var faturaRepo = new FaturaRepository(context);
        var parcelamentoDeteccaoService = new ParcelamentoDeteccaoService(new ParcelamentoRepository(context), registroRepo);

        var clienteId = Guid.NewGuid();
        var contaId = Guid.NewGuid();
        var conta = CriarCartao(contaId, clienteId);
        var sut = CriarSut(context, registroRepo, faturaRepo, conta, parcelamentoDeteccaoService);

        // Estado real do cliente teste: fatura C6 10/2026 já tem Anthropic + IOF de uma importação anterior.
        await registroRepo.AdicionarAsync(new RegistroDiario
        {
            Id = Guid.NewGuid(), ClienteId = clienteId, ContaBancariaId = contaId, Data = new DateOnly(2026, 9, 23),
            Inicio = 0m, SaldoFinal = -119.58m, Entradas = new(), ContasReceber = new(), ContasPagar = new(),
            Saidas = new()
            {
                new ItemFinanceiroSaida { Id = Guid.NewGuid(), Descricao = "Anthropic", Valor = 115.54m, Categoria = "Assinaturas" },
                new ItemFinanceiroSaida { Id = Guid.NewGuid(), Descricao = "IOF", Valor = 4.04m, Categoria = "Taxas" },
            },
        });

        // "01/04/2026" é a data da COMPRA original (planilha real do C6); a parcela vai pro
        // vencimento da fatura depois do filtro de período (ver ImportacaoService.Planejar).
        var csv = "Data;Descricao;Valor\n01/04/2026;MercadoLivre - parcela 7/7;100,00\n";
        var arquivo = CriarArquivoTexto("fatura.csv", csv);

        var resultado = await sut.ImportarArquivoAsync(
            contaId, clienteId, "cliente", arquivo, null, null,
            banco: "C6", dataVencimentoFatura: new DateOnly(2026, 10, 20), dataFechamentoFatura: new DateOnly(2026, 10, 13),
            competenciaFatura: "2026-10");

        Assert.Equal(1, resultado.TotalImportadas);
        Assert.Empty(resultado.AvisosParcelamento);
        var parcelamento = Assert.Single(resultado.ParcelamentosDetectados);
        Assert.Equal("Quitado", parcelamento.Status);

        // A compra entrou no vencimento da fatura (20/10/2026), não em 01/04 — a data original
        // fica preservada só pra exibição.
        var registros = await registroRepo.ListarPorContaAsync(contaId);
        var itemParcela = registros.SelectMany(r => r.Saidas).Single(s => s.Descricao.Contains("MercadoLivre"));
        var registroDaParcela = registros.Single(r => r.Saidas.Contains(itemParcela));
        Assert.Equal(new DateOnly(2026, 10, 20), registroDaParcela.Data); // vencimento da fatura
        Assert.Equal(new DateOnly(2026, 4, 1), itemParcela.DataCompraOriginal);
    }

    // Reteste 22/11 (fatura Nubank, vence 06/11, fecha 29/10): o modal propõe 29/09 → 23/10 (datas
    // do arquivo). As linhas que não são parcela já estavam no app; as parcelas são da compra de
    // 29/09. Antes, a parcela ia pro fechamento ANTES do filtro, saía do período e a importação
    // dizia "todas já foram importadas" enquanto a prévia contava as parcelas como novas.
    private const string FaturaNubank =
        "Data;Descricao;Valor\n" +
        "29/09/2026;Loja A - Parcela 2/5;50,00\n" +
        "29/09/2026;Loja B - Parcela 3/6;70,00\n" +
        "29/09/2026;Loja C - Parcela 1/3;30,00\n" +
        "05/10/2026;Mercado;120,00\n" +
        "23/10/2026;Uber;19,95\n";

    private static async Task<(AppDbContext Context, RegistroRepository Registros, ImportacaoService Sut, ContaBancaria Conta)> CenarioNubankAsync()
    {
        var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var registroRepo = new RegistroRepository(context);
        var conta = CriarCartao(Guid.NewGuid(), Guid.NewGuid());
        var sut = CriarSut(context, registroRepo, new FaturaRepository(context), conta,
            new ParcelamentoDeteccaoService(new ParcelamentoRepository(context), registroRepo));
        foreach (var (data, descricao, valor) in new[] { (new DateOnly(2026, 10, 5), "Mercado", 120m), (new DateOnly(2026, 10, 23), "Uber", 19.95m) })
            await registroRepo.AdicionarAsync(new RegistroDiario
            {
                Id = Guid.NewGuid(), ClienteId = conta.ClienteId, ContaBancariaId = conta.Id, Data = data,
                Saidas = new() { new ItemFinanceiroSaida { Id = Guid.NewGuid(), Descricao = descricao, Valor = valor, Categoria = "Outros" } },
            });
        return (context, registroRepo, sut, conta);
    }

    [Fact]
    public async Task ImportarArquivoAsync_PeriodoPadraoDoModal_ImportaAsParcelasNoVencimentoIgualAPrevia()
    {
        var (context, registros, sut, conta) = await CenarioNubankAsync();
        using var _ = context;
        var (inicio, fim, vencimento) = (new DateOnly(2026, 9, 29), new DateOnly(2026, 10, 23), new DateOnly(2026, 11, 6));

        var previa = await sut.PreviewAsync(conta.Id, conta.ClienteId, "cliente", CriarArquivoTexto("nubank.csv", FaturaNubank),
            inicio, fim, dataVencimentoFatura: vencimento);
        var resultado = await sut.ImportarArquivoAsync(conta.Id, conta.ClienteId, "cliente", CriarArquivoTexto("nubank.csv", FaturaNubank),
            inicio, fim, banco: "Nubank", dataVencimentoFatura: vencimento, dataFechamentoFatura: new DateOnly(2026, 10, 29));

        Assert.Equal((3, 3), (previa.TotalNovas, resultado.TotalImportadas));
        var parcelas = (await registros.ListarPorContaAsync(conta.Id)).SelectMany(r => r.Saidas.Select(sd => (r.Data, Item: sd)))
            .Where(x => x.Item.NumeroParcela.HasValue).ToList();
        Assert.Equal(3, parcelas.Count);
        Assert.All(parcelas, p => Assert.Equal((vencimento, (DateOnly?)inicio), (p.Data, p.Item.DataCompraOriginal)));
    }

    [Fact]
    public async Task ImportarArquivoAsync_ReimportarAMesmaFatura_DizQuaisJaEstavamNoAppENaoDuplica()
    {
        var (context, registros, sut, conta) = await CenarioNubankAsync();
        using var _ = context;
        async Task Importar() => await sut.ImportarArquivoAsync(conta.Id, conta.ClienteId, "cliente",
            CriarArquivoTexto("nubank.csv", FaturaNubank), new DateOnly(2026, 9, 29), new DateOnly(2026, 10, 23),
            banco: "Nubank", dataVencimentoFatura: new DateOnly(2026, 11, 6));
        await Importar();

        var ex = await Assert.ThrowsAsync<CaixaDiario.API.Exceptions.ApiException>(Importar);

        Assert.Equal("Nenhuma linha nova para importar: 5 já importada(s).", ex.Message);
        var descartadas = Assert.IsType<List<CaixaDiario.API.DTOs.Importacao.LinhaDescartadaDto>>(ex.Detalhes);
        Assert.Contains(descartadas, d => d.Descricao == "Loja A - Parcela 2/5" && d.Detalhe == "já importada: \"Loja A - Parcela 2/5\" em 06/11/2026");
        Assert.Equal(5, (await registros.ListarPorContaAsync(conta.Id)).SelectMany(r => r.Saidas).Count());
    }

    [Fact]
    public async Task ImportarArquivoAsync_DeteccaoDeParcelamentoFalha_ImportaACompraNormalComAviso()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var context = new AppDbContext(options);
        var registroRepo = new RegistroRepository(context);
        var faturaRepo = new FaturaRepository(context);

        var parcelamentoDeteccaoServiceMock = new Mock<IParcelamentoDeteccaoService>();
        parcelamentoDeteccaoServiceMock
            .Setup(s => s.ProcessarParcelaDetectadaAsync(
                It.IsAny<ContaBancaria>(), It.IsAny<DateOnly>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<decimal>()))
            .ThrowsAsync(new InvalidOperationException("relation \"parcelamentos\" does not exist"));

        var clienteId = Guid.NewGuid();
        var contaId = Guid.NewGuid();
        var conta = CriarCartao(contaId, clienteId);
        var sut = CriarSut(context, registroRepo, faturaRepo, conta, parcelamentoDeteccaoServiceMock.Object);

        var csv = "Data;Descricao;Valor\n01/04/2026;MercadoLivre - parcela 7/7;100,00\n";
        var arquivo = CriarArquivoTexto("fatura.csv", csv);

        var resultado = await sut.ImportarArquivoAsync(
            contaId, clienteId, "cliente", arquivo, null, null,
            banco: "C6", dataVencimentoFatura: new DateOnly(2026, 10, 20));

        // A compra entrou normal, só sem o vínculo de parcelamento — a importação nunca lança.
        Assert.Equal(1, resultado.TotalImportadas);
        Assert.Empty(resultado.ParcelamentosDetectados);
        var aviso = Assert.Single(resultado.AvisosParcelamento);
        Assert.Contains("MercadoLivre - parcela 7/7", aviso);

        var registros = await registroRepo.ListarPorContaAsync(contaId);
        var saida = Assert.Single(registros.SelectMany(r => r.Saidas));
        Assert.Null(saida.ParcelamentoId);
    }

    [Fact]
    public async Task ImportarArquivoAsync_MesmoBancoECompetenciaEmDuasImportacoes_ReaproveitaAFaturaExistente()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var context = new AppDbContext(options);
        var registroRepo = new RegistroRepository(context);
        var faturaRepo = new FaturaRepository(context);
        var parcelamentoDeteccaoService = new ParcelamentoDeteccaoService(new ParcelamentoRepository(context), registroRepo);

        var clienteId = Guid.NewGuid();
        var contaId = Guid.NewGuid();
        var conta = CriarCartao(contaId, clienteId);
        var sut = CriarSut(context, registroRepo, faturaRepo, conta, parcelamentoDeteccaoService);

        var primeira = await sut.ImportarArquivoAsync(
            contaId, clienteId, "cliente",
            CriarArquivoTexto("fatura1.csv", "Data;Descricao;Valor\n23/09/2026;Anthropic;115,54\n"),
            null, null, banco: "C6", dataVencimentoFatura: new DateOnly(2026, 10, 20), competenciaFatura: "2026-10");

        var segunda = await sut.ImportarArquivoAsync(
            contaId, clienteId, "cliente",
            CriarArquivoTexto("fatura2.csv", "Data;Descricao;Valor\n01/04/2026;MercadoLivre - parcela 7/7;100,00\n"),
            null, null, banco: "C6", dataVencimentoFatura: new DateOnly(2026, 10, 20), competenciaFatura: "2026-10");

        Assert.Equal(primeira.FaturaId, segunda.FaturaId);
        Assert.Single(await faturaRepo.ListarPorContaAsync(contaId));
    }
}
