using CaixaDiario.API.Data;
using CaixaDiario.API.DTOs.FaturasCartao;
using CaixaDiario.API.DTOs.Registros;
using CaixaDiario.API.Exceptions;
using CaixaDiario.API.Models;
using CaixaDiario.API.Repositories;
using CaixaDiario.API.Repositories.Interfaces;
using CaixaDiario.API.Services;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace CaixaDiario.Tests.Services;

// Money Vision ("Pagar fatura criou entrada no cartão sem saída + faturas ainda sem vínculo"):
// cenário do cliente teste — conta Cartões com Nubank 09/2026 e C6 10/2026, repositórios reais.
public class PagamentoFaturaVinculoTests : IDisposable
{
    private readonly AppDbContext _context = new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly RegistroRepository _registros;
    private readonly PagamentoFaturaRepository _pagamentos;
    private readonly FaturaRepository _faturas;
    private readonly FaturaCartaoService _sut;
    private static readonly Guid Cliente = Guid.NewGuid();
    private readonly ContaBancaria _nubank = new() { Id = Guid.NewGuid(), ClienteId = Cliente, Nome = "Nubank", Tipo = "ContaCorrente", Ativa = true, SaldoInicial = 5000m };
    private readonly ContaBancaria _cartoes = new() { Id = Guid.NewGuid(), ClienteId = Cliente, Nome = "Cartões", Tipo = "CartaoCredito", Ativa = true };

    public PagamentoFaturaVinculoTests()
    {
        _registros = new RegistroRepository(_context);
        _pagamentos = new PagamentoFaturaRepository(_context);
        _faturas = new FaturaRepository(_context);
        _context.ContasBancarias.AddRange(_nubank, _cartoes);
        _context.SaveChanges();
        _sut = new FaturaCartaoService(
            new ContaBancariaRepository(_context), _registros, _pagamentos, new CategoriaRepository(_context),
            Mock.Of<IAuditService>(), _context, _faturas, new TransferenciaRepository(_context),
            Mock.Of<IParcelamentoDeteccaoService>(), new ParcelamentoRepository(_context));
    }

    public void Dispose() => _context.Dispose();

    private Fatura NovaFatura(string banco, string competencia, DateOnly vencimento, DateTime? criadoEm = null)
    {
        var fatura = new Fatura
        {
            Id = Guid.NewGuid(), ClienteId = Cliente, ContaBancariaId = _cartoes.Id, Banco = banco, Competencia = competencia,
            DataFechamento = vencimento.AddDays(-7), DataVencimento = vencimento, CriadoEm = criadoEm ?? DateTime.UtcNow,
        };
        _context.Faturas.Add(fatura);
        _context.SaveChanges();
        return fatura;
    }

    private async Task<RegistroDiario> DiaAsync(ContaBancaria conta, DateOnly data)
    {
        var dia = await _registros.ObterPorContaEDataAsync(conta.Id, data);
        if (dia != null) return dia;
        dia = new RegistroDiario { Id = Guid.NewGuid(), ClienteId = Cliente, ContaBancariaId = conta.Id, Data = data };
        _context.RegistrosDiarios.Add(dia);
        await _context.SaveChangesAsync();
        return dia;
    }

    private async Task CompraAsync(Fatura fatura, DateOnly data, decimal valor)
    {
        var dia = await DiaAsync(_cartoes, data);
        dia.Saidas = new List<ItemFinanceiroSaida>(dia.Saidas)
            { new() { Id = Guid.NewGuid(), Descricao = "Compra", Valor = valor, Categoria = "Mercado", FaturaId = fatura.Id } };
        dia.SaldoFinal -= valor;
        await _context.SaveChangesAsync();
    }

    private async Task<Guid> TransferenciaParaOCartaoAsync(DateOnly data, decimal valor)
    {
        var transferencia = new Transferencia { Id = Guid.NewGuid(), ClienteId = Cliente, ContaOrigemId = _nubank.Id, ContaDestinoId = _cartoes.Id, Data = data, Valor = valor };
        _context.Transferencias.Add(transferencia);
        var origem = await DiaAsync(_nubank, data);
        origem.Saidas = new List<ItemFinanceiroSaida>(origem.Saidas)
            { new() { Id = Guid.NewGuid(), Descricao = "Pagamento de fatura", Valor = valor, Categoria = "Transferência", TipoCusto = LancamentoFiltro.TipoTransferencia, TransferenciaId = transferencia.Id } };
        var destino = await DiaAsync(_cartoes, data);
        var entradaId = Guid.NewGuid();
        destino.Entradas = new List<ItemFinanceiro>(destino.Entradas)
            { new() { Id = entradaId, Descricao = "Pagamento de fatura", Valor = valor, Categoria = "Transferência", TipoCusto = LancamentoFiltro.TipoTransferencia, TransferenciaId = transferencia.Id } };
        destino.SaldoFinal += valor;
        await _context.SaveChangesAsync();
        return entradaId;
    }

    // O +1.890,70 de 05/11: entrada no cartão com PagamentoFatura, sem saída em conta nenhuma.
    private async Task<PagamentoFatura> PagamentoSemOrigemAsync(Fatura fatura, DateOnly data, decimal valor)
    {
        var pagamento = new PagamentoFatura
        {
            Id = Guid.NewGuid(), ClienteId = Cliente, ContaCartaoId = _cartoes.Id, ContaOrigemId = _nubank.Id,
            Competencia = fatura.Competencia, FaturaId = fatura.Id, ValorPago = valor, Data = data, CriadoEm = DateTime.UtcNow,
        };
        _context.PagamentosFatura.Add(pagamento);
        var dia = await DiaAsync(_cartoes, data);
        dia.Entradas = new List<ItemFinanceiro>(dia.Entradas)
            { new() { Id = Guid.NewGuid(), Descricao = $"Pagamento fatura {fatura.Competencia}", Valor = valor, TipoCusto = LancamentoFiltro.TipoPagamentoFatura, PagamentoFaturaId = pagamento.Id } };
        dia.SaldoFinal += valor;
        await _context.SaveChangesAsync();
        return pagamento;
    }

    private async Task<FaturaCartaoDto> FaturaAsync(Guid id) =>
        (await _sut.ListarFaturasAsync(_cartoes.Id, Cliente, "cliente")).Single(f => f.Id == id);

    private async Task<decimal> SaldoDoCartaoAsync() =>
        (await _registros.ListarPorContaAsync(_cartoes.Id)).SelectMany(r => r.Entradas).Sum(e => e.Valor)
        - (await _registros.ListarPorContaAsync(_cartoes.Id)).SelectMany(r => r.Saidas).Sum(s => s.Valor);

    [Fact]
    public async Task PagarFaturaAsync_SemContaDeOrigem_Lanca400ENaoCriaNada()
    {
        var fatura = NovaFatura("Nubank", "2026-09", new DateOnly(2026, 9, 28));
        await CompraAsync(fatura, new DateOnly(2026, 9, 10), 2021.94m);

        var ex = await Assert.ThrowsAsync<ApiException>(() => _sut.PagarFaturaAsync(_cartoes.Id,
            new PagarFaturaDto { ContaOrigemId = Guid.Empty, Data = new DateOnly(2026, 11, 5), Competencia = "2026-09", FaturaId = fatura.Id, Valor = 1890.70m },
            Cliente, "cliente"));

        Assert.Equal((400, "contaOrigemId"), (ex.StatusCode, ex.Campo));
        Assert.Empty(await _pagamentos.ListarPorContaCartaoAsync(_cartoes.Id));
    }

    [Fact]
    public async Task PagarFaturaAsync_ComContaDeOrigem_CriaASaidaEAEntradaDoMesmoPagamento()
    {
        var fatura = NovaFatura("Nubank", "2026-09", new DateOnly(2026, 9, 28));
        await CompraAsync(fatura, new DateOnly(2026, 9, 10), 2021.94m);

        var pago = await _sut.PagarFaturaAsync(_cartoes.Id,
            new PagarFaturaDto { ContaOrigemId = _nubank.Id, Data = new DateOnly(2026, 10, 5), Competencia = "2026-09", FaturaId = fatura.Id },
            Cliente, "cliente");

        var saida = Assert.Single((await _registros.ObterPorContaEDataAsync(_nubank.Id, new DateOnly(2026, 10, 5)))!.Saidas);
        var entrada = Assert.Single((await _registros.ObterPorContaEDataAsync(_cartoes.Id, new DateOnly(2026, 10, 5)))!.Entradas);
        Assert.Equal((pago.Id, pago.Id, 2021.94m, 2021.94m), (saida.PagamentoFaturaId!.Value, entrada.PagamentoFaturaId!.Value, saida.Valor, entrada.Valor));
        Assert.Equal("Paga", (await FaturaAsync(fatura.Id)).Status);
    }

    [Fact]
    public async Task ListarFaturasAsync_PagamentoSemOrigem_NaoAbateEOfereceOPagamentoDe0510()
    {
        var fatura = NovaFatura("Nubank", "2026-09", new DateOnly(2026, 9, 28));
        await CompraAsync(fatura, new DateOnly(2026, 9, 10), 2021.94m);
        var entrada0510 = await TransferenciaParaOCartaoAsync(new DateOnly(2026, 10, 5), 2021.94m);
        var semOrigem = await PagamentoSemOrigemAsync(fatura, new DateOnly(2026, 11, 5), 1890.70m);

        var dto = await FaturaAsync(fatura.Id);

        Assert.Equal(("Fechada", 0m, 2021.94m), (dto.Status, dto.ValorPago, dto.SaldoDevedor));
        Assert.Equal((semOrigem.Id, 1890.70m), (Assert.Single(dto.PagamentosSemOrigem).PagamentoId, dto.PagamentosSemOrigem[0].Valor));
        var oferta = Assert.Single(dto.PagamentosExistentes);
        Assert.Equal((entrada0510, new DateOnly(2026, 10, 5), 2021.94m), (oferta.LancamentoId, oferta.Data, oferta.Valor));
    }

    [Fact]
    public async Task VincularPagamentoExistenteAsync_Transferencia0510_FaturaNubankFicaPagaSemMudarOSaldo()
    {
        var fatura = NovaFatura("Nubank", "2026-09", new DateOnly(2026, 9, 28));
        await CompraAsync(fatura, new DateOnly(2026, 9, 10), 2021.94m);
        var entrada0510 = await TransferenciaParaOCartaoAsync(new DateOnly(2026, 10, 5), 2021.94m);
        var saldoAntes = await SaldoDoCartaoAsync();

        await _sut.VincularPagamentoExistenteAsync(_cartoes.Id,
            new VincularPagamentoExistenteDto { FaturaId = fatura.Id, Competencia = "2026-09", LancamentoId = entrada0510, Data = new DateOnly(2026, 10, 5) },
            Cliente, "cliente");

        var dto = await FaturaAsync(fatura.Id);
        Assert.Equal(("Paga", 2021.94m), (dto.Status, dto.ValorPago));
        Assert.Equal(saldoAntes, await SaldoDoCartaoAsync());
    }

    // Reteste 22/11: o +1.890,70 é pagamento de verdade — sem a saída achada, nunca é apagado sozinho.
    [Fact]
    public async Task RepararPagamentoSemOrigemAsync_SemSaidaEmContaNenhuma_NaoApagaEContinuaPedindoAOrigem()
    {
        var fatura = NovaFatura("Nubank", "2026-11", new DateOnly(2026, 11, 6));
        var semOrigem = await PagamentoSemOrigemAsync(fatura, new DateOnly(2026, 11, 5), 1890.70m);

        var reatado = await _sut.RepararPagamentoSemOrigemAsync(semOrigem);

        Assert.False(reatado);
        Assert.NotNull(await _pagamentos.ObterPorIdAsync(semOrigem.Id));
        Assert.Single(await _sut.ListarPagamentosSemOrigemAsync(_cartoes.Id));
    }

    [Fact]
    public async Task RepararPagamentoSemOrigemAsync_SaidaSoltaUmDiaAntes_ReataEMoveOPagamentoProDiaDela()
    {
        var fatura = NovaFatura("Nubank", "2026-11", new DateOnly(2026, 11, 6));
        await CompraAsync(fatura, new DateOnly(2026, 10, 10), 1890.70m);
        var semOrigem = await PagamentoSemOrigemAsync(fatura, new DateOnly(2026, 11, 5), 1890.70m);
        var origem = await DiaAsync(_nubank, new DateOnly(2026, 11, 4));
        origem.Saidas = new() { new() { Id = Guid.NewGuid(), Descricao = "Pagamento de fatura", Valor = 1890.70m, Categoria = "", FitId = "nb-1104" } };
        await _context.SaveChangesAsync();

        var reatado = await _sut.RepararPagamentoSemOrigemAsync(semOrigem);

        Assert.True(reatado);
        Assert.Equal(new DateOnly(2026, 11, 4), (await _pagamentos.ObterPorIdAsync(semOrigem.Id))!.Data);
        Assert.Equal(("Paga", 1890.70m), ((await FaturaAsync(fatura.Id)).Status, (await FaturaAsync(fatura.Id)).ValorPago));
    }

    // Reteste 22/11, item 2: o +1.890,70 de 05/11 estava na Nubank 2026-09 (vence 28/09, já paga em
    // 05/10). A regra do vencimento manda pra Nubank 2026-11 (vence 06/11), e o +2.021,94 de 05/10
    // passa a pagar a 2026-09.
    [Fact]
    public async Task ReapontarPagamentosAsync_PagamentoNaFaturaDeOutroCiclo_VaiPraFaturaDoVencimentoMaisProximo()
    {
        var nubank09 = NovaFatura("Nubank", "2026-09", new DateOnly(2026, 9, 28));
        var nubank11 = NovaFatura("Nubank", "2026-11", new DateOnly(2026, 11, 6));
        await CompraAsync(nubank09, new DateOnly(2026, 9, 10), 2021.94m);
        await CompraAsync(nubank11, new DateOnly(2026, 10, 10), 1890.70m);
        await TransferenciaParaOCartaoAsync(new DateOnly(2026, 10, 5), 2021.94m);
        var pago = await _sut.PagarFaturaAsync(_cartoes.Id,
            new PagarFaturaDto { ContaOrigemId = _nubank.Id, Data = new DateOnly(2026, 11, 5), Competencia = "2026-09", FaturaId = nubank09.Id, Valor = 1890.70m },
            Cliente, "cliente");

        var mudancas = await _sut.ReapontarPagamentosAsync(_cartoes.Id, confirmar: true);
        await _sut.AutoVincularPagamentosAsync(_cartoes.Id);

        Assert.Equal(("Nubank 2026-09", "Nubank 2026-11"), (Assert.Single(mudancas).De, mudancas[0].Para));
        Assert.Equal(("Paga", 1890.70m), ((await FaturaAsync(nubank11.Id)).Status, (await FaturaAsync(nubank11.Id)).ValorPago));
        Assert.Equal(("Paga", 2021.94m), ((await FaturaAsync(nubank09.Id)).Status, (await FaturaAsync(nubank09.Id)).ValorPago));
        var entrada = (await _registros.ObterPorContaEDataAsync(_cartoes.Id, new DateOnly(2026, 11, 5)))!.Entradas.Single(e => e.PagamentoFaturaId == pago.Id);
        Assert.Equal("Pagamento fatura 2026-11", entrada.Descricao);
    }

    [Theory]
    [InlineData("2026-11-05", "nubank-11")] // 1 dia antes do vencimento de 06/11
    [InlineData("2026-10-05", "nubank-09")] // 7 dias depois do vencimento de 28/09
    public void EscolherFaturaDoPagamento_ValorBatendoComDuas_FicaComAVencimentoMaisPerto(string data, string esperada)
    {
        var faturas = new[]
        {
            new FaturaCartaoDto { Id = Guid.Parse("00000000-0000-0000-0000-000000000009"), Banco = "Nubank", Competencia = "2026-09", DataVencimento = new DateOnly(2026, 9, 28), SaldoDevedor = 500m },
            new FaturaCartaoDto { Id = Guid.Parse("00000000-0000-0000-0000-000000000011"), Banco = "Nubank", Competencia = "2026-11", DataVencimento = new DateOnly(2026, 11, 6), SaldoDevedor = 500m },
        };

        var escolhida = FaturaCartaoService.EscolherFaturaDoPagamento(faturas, DateOnly.Parse(data), 500m, "Nubank");

        Assert.Equal(esperada, escolhida?.Competencia == "2026-11" ? "nubank-11" : "nubank-09");
    }

    [Fact]
    public void EscolherFaturaDoPagamento_ForaDaJanelaDoVencimento_NaoEscolhe()
    {
        var faturas = new[] { new FaturaCartaoDto { Id = Guid.NewGuid(), Banco = "Nubank", Competencia = "2026-09", DataVencimento = new DateOnly(2026, 9, 28), SaldoDevedor = 1890.70m } };

        Assert.Null(FaturaCartaoService.EscolherFaturaDoPagamento(faturas, new DateOnly(2026, 11, 5), 1890.70m, "Nubank"));
    }

    // Reteste 22/11, item 3: Nubank 11/2026 = 1.910,65 em compras − 19,95 de estorno = 1.890,70.
    [Fact]
    public async Task ListarFaturasAsync_EstornoNaFatura_DescontaDoTotalEContaOEstorno()
    {
        var nubank11 = NovaFatura("Nubank", "2026-11", new DateOnly(2026, 11, 6));
        await CompraAsync(nubank11, new DateOnly(2026, 10, 10), 1910.65m);
        var dia = await DiaAsync(_cartoes, new DateOnly(2026, 10, 16));
        dia.Entradas = new() { new() { Id = Guid.NewGuid(), Descricao = "Estorno de Uber (NuPay)", Valor = 19.95m, FaturaId = nubank11.Id } };
        await _context.SaveChangesAsync();

        var dto = await FaturaAsync(nubank11.Id);

        Assert.Equal((1890.70m, 1, 19.95m), (dto.ValorTotal, dto.QuantidadeEstornos, dto.ValorEstornos));
    }

    // Reteste 22/11, item 4: fatura "Não informado" 2026-09 → banco Nubank, vira a Nubank 2026-09.
    [Fact]
    public async Task DefinirBancoAsync_FaturaDoMesmoMesDoBanco_JuntaAsDuas()
    {
        var nubank09 = NovaFatura("Nubank", "2026-09", new DateOnly(2026, 9, 28), new DateTime(2026, 9, 1));
        var semBanco = NovaFatura("Não informado", "2026-09", new DateOnly(2026, 9, 28), new DateTime(2026, 9, 2));
        await CompraAsync(nubank09, new DateOnly(2026, 9, 10), 2000m);
        await CompraAsync(semBanco, new DateOnly(2026, 9, 12), 21.94m);

        await _sut.DefinirBancoAsync(_cartoes.Id, new DefinirBancoFaturaDto { FaturaId = semBanco.Id, Competencia = "2026-09", Banco = "Nubank" }, Cliente, "cliente");

        var unica = Assert.Single(await _sut.ListarFaturasAsync(_cartoes.Id, Cliente, "cliente"));
        Assert.Equal((nubank09.Id, "Nubank", 2021.94m), (unica.Id!.Value, unica.Banco, unica.ValorTotal));
    }

    [Fact]
    public async Task RepararPagamentoSemOrigemAsync_SaidaPerdeuSoAMarca_ReataSemApagarNada()
    {
        var fatura = NovaFatura("Nubank", "2026-09", new DateOnly(2026, 9, 28));
        var pagamento = await PagamentoSemOrigemAsync(fatura, new DateOnly(2026, 11, 5), 1890.70m);
        var origem = await DiaAsync(_nubank, new DateOnly(2026, 11, 5));
        origem.Saidas = new() { new() { Id = Guid.NewGuid(), Descricao = "Pagamento fatura 2026-09 — Cartões", Valor = 1890.70m, Categoria = "Outros" } };
        await _context.SaveChangesAsync();

        var reatado = await _sut.RepararPagamentoSemOrigemAsync(pagamento);

        Assert.True(reatado);
        Assert.Equal(pagamento.Id, Assert.Single((await _registros.ObterPorContaEDataAsync(_nubank.Id, new DateOnly(2026, 11, 5)))!.Saidas).PagamentoFaturaId);
        Assert.Empty(await _sut.ListarPagamentosSemOrigemAsync(_cartoes.Id));
    }

    [Fact]
    public async Task InformarOrigemPagamentoAsync_SemSaidaNaConta_CriaASaidaETiraDeSemOrigem()
    {
        var fatura = NovaFatura("Nubank", "2026-09", new DateOnly(2026, 9, 28));
        await CompraAsync(fatura, new DateOnly(2026, 9, 10), 1890.70m);
        var pagamento = await PagamentoSemOrigemAsync(fatura, new DateOnly(2026, 11, 5), 1890.70m);

        await _sut.InformarOrigemPagamentoAsync(pagamento.Id, new InformarOrigemPagamentoDto { ContaOrigemId = _nubank.Id }, Cliente, "cliente");

        var saida = Assert.Single((await _registros.ObterPorContaEDataAsync(_nubank.Id, new DateOnly(2026, 11, 5)))!.Saidas);
        Assert.Equal((1890.70m, pagamento.Id), (saida.Valor, saida.PagamentoFaturaId!.Value));
        Assert.Equal("Paga", (await FaturaAsync(fatura.Id)).Status);
    }

    [Fact]
    public async Task JuntarFaturasAsync_C6DivididaEmDuas_UmaFaturaPagaPelaTransferenciaDe2010()
    {
        var c6 = NovaFatura("C6", "2026-10", new DateOnly(2026, 10, 15), new DateTime(2026, 10, 1));
        var c6Partida = NovaFatura("C6", "2026-10", new DateOnly(2026, 10, 15), new DateTime(2026, 10, 3));
        await CompraAsync(c6, new DateOnly(2026, 9, 20), 349.17m);
        await CompraAsync(c6Partida, new DateOnly(2026, 9, 25), 119.58m);
        await TransferenciaParaOCartaoAsync(new DateOnly(2026, 10, 20), 468.75m);

        await _sut.JuntarFaturasAsync(_cartoes.Id, new JuntarFaturasDto { FaturaMantidaId = c6.Id, FaturaRemovidaId = c6Partida.Id }, Cliente, "cliente");

        var faturasC6 = (await _sut.ListarFaturasAsync(_cartoes.Id, Cliente, "cliente")).Where(f => f.Banco == "C6").ToList();
        var unica = Assert.Single(faturasC6);
        Assert.Equal((468.75m, 468.75m, "Paga"), (unica.ValorTotal, unica.ValorPago, unica.Status));
    }

    [Fact]
    public async Task ExcluirPagamentoAsync_PagamentoCriadoPeloApp_ExcluiOsDoisLados()
    {
        var fatura = NovaFatura("Nubank", "2026-09", new DateOnly(2026, 9, 28));
        await CompraAsync(fatura, new DateOnly(2026, 9, 10), 500m);
        var pago = await _sut.PagarFaturaAsync(_cartoes.Id,
            new PagarFaturaDto { ContaOrigemId = _nubank.Id, Data = new DateOnly(2026, 10, 5), Competencia = "2026-09", FaturaId = fatura.Id },
            Cliente, "cliente");

        await _sut.ExcluirPagamentoAsync(pago.Id, Cliente, "cliente");

        Assert.Empty((await _registros.ObterPorContaEDataAsync(_nubank.Id, new DateOnly(2026, 10, 5)))!.Saidas);
        Assert.Empty((await _registros.ObterPorContaEDataAsync(_cartoes.Id, new DateOnly(2026, 10, 5)))!.Entradas);
        Assert.Null(await _pagamentos.ObterPorIdAsync(pago.Id));
    }

    [Fact]
    public async Task DesvincularPagamentoAsync_TransferenciaVinculada_MantemOPagamentoNoCartao()
    {
        var fatura = NovaFatura("Nubank", "2026-09", new DateOnly(2026, 9, 28));
        await CompraAsync(fatura, new DateOnly(2026, 9, 10), 2021.94m);
        var entrada = await TransferenciaParaOCartaoAsync(new DateOnly(2026, 10, 5), 2021.94m);
        var pago = await _sut.VincularPagamentoExistenteAsync(_cartoes.Id,
            new VincularPagamentoExistenteDto { FaturaId = fatura.Id, Competencia = "2026-09", LancamentoId = entrada, Data = new DateOnly(2026, 10, 5) },
            Cliente, "cliente");

        await _sut.DesvincularPagamentoAsync(pago.Id, Cliente, "cliente");

        var item = Assert.Single((await _registros.ObterPorContaEDataAsync(_cartoes.Id, new DateOnly(2026, 10, 5)))!.Entradas);
        Assert.Equal((entrada, (Guid?)null), (item.Id, item.PagamentoFaturaId));
    }
}

// O Caixa só manda parte dos campos de um lançamento — salvar o dia não pode apagar o vínculo do
// pagamento de fatura nem a fatura das compras.
public class RegistroServicePagamentoFaturaTests
{
    private readonly Mock<IRegistroRepository> _repo = new();
    private readonly RegistroService _sut;
    private static readonly Guid Cliente = Guid.NewGuid();
    private static readonly DateOnly Data = new(2026, 11, 5);
    private readonly RegistroDiario _dia;
    private readonly Guid _pagamentoId = Guid.NewGuid();
    private readonly Guid _faturaId = Guid.NewGuid();

    public RegistroServicePagamentoFaturaTests()
    {
        var conta = new ContaBancaria { Id = Guid.NewGuid(), ClienteId = Cliente, Nome = "Nubank", Tipo = "ContaCorrente", Ativa = true };
        _dia = new RegistroDiario
        {
            Id = Guid.NewGuid(), ClienteId = Cliente, ContaBancariaId = conta.Id, Data = Data,
            Saidas = new()
            {
                new() { Id = Guid.NewGuid(), Descricao = "Pagamento fatura 2026-09 — Cartões", Valor = 1890.70m, Categoria = "Pagamento de fatura", TipoCusto = LancamentoFiltro.TipoPagamentoFatura, PagamentoFaturaId = _pagamentoId },
                new() { Id = Guid.NewGuid(), Descricao = "Mercado", Valor = 80m, Categoria = "Mercado", FaturaId = _faturaId },
            },
        };
        _repo.Setup(r => r.ObterPorIdAsync(_dia.Id)).ReturnsAsync(_dia);
        _repo.Setup(r => r.ListarPorClienteAsync(Cliente)).ReturnsAsync(new List<RegistroDiario> { _dia });
        _repo.Setup(r => r.AtualizarAsync(It.IsAny<RegistroDiario>())).ReturnsAsync((RegistroDiario r) => r);
        var contas = new Mock<IContaBancariaRepository>();
        contas.Setup(c => c.ListarPorClienteAsync(Cliente)).ReturnsAsync(new List<ContaBancaria> { conta });
        var conciliacao = new Mock<IConciliacaoService>();
        conciliacao.Setup(c => c.ListarSugestoesAsync(It.IsAny<Guid>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Guid?>()))
            .ReturnsAsync(new List<CaixaDiario.API.DTOs.Conciliacao.SugestaoVinculoDto>());
        _sut = new RegistroService(_repo.Object, Mock.Of<IAuditService>(), Mock.Of<IRecorrenciaService>(), contas.Object, conciliacao.Object, Mock.Of<ICategoriaRepository>());
    }

    // O que o Caixa manda: os campos do DTO, sem PagamentoFaturaId/FaturaId.
    private CriarRegistroDto DoCaixa(Func<ItemFinanceiroSaida, bool>? manter = null) => new()
    {
        Id = _dia.Id, ClienteId = Cliente, Data = Data, Entradas = new(), ContasReceber = new(), ContasPagar = new(),
        Saidas = _dia.Saidas.Where(manter ?? (_ => true))
            .Select(s => new ItemFinanceiroSaidaDto { Id = s.Id, Descricao = s.Descricao, Valor = s.Valor, Categoria = s.Categoria, TipoCusto = s.TipoCusto })
            .ToList(),
    };

    [Fact]
    public async Task SalvarAsync_CaixaSemOsVinculos_MantemOPagamentoDeFaturaEAFaturaDaCompra()
    {
        await _sut.SalvarAsync(DoCaixa(), "cliente");

        Assert.Equal((_pagamentoId, _faturaId), (_dia.Saidas[0].PagamentoFaturaId!.Value, _dia.Saidas[1].FaturaId!.Value));
    }

    [Fact]
    public async Task SalvarAsync_CaixaRemoveOLadoDoPagamentoDeFatura_Lanca400()
    {
        var dto = DoCaixa(s => !s.PagamentoFaturaId.HasValue);

        var ex = await Assert.ThrowsAsync<ApiException>(() => _sut.SalvarAsync(dto, "cliente"));

        Assert.Equal(400, ex.StatusCode);
        _repo.Verify(r => r.AtualizarAsync(It.IsAny<RegistroDiario>()), Times.Never);
    }
}
