using CaixaDiario.API.Models;
using CaixaDiario.API.Services;

namespace CaixaDiario.Tests.Services;

public class OrcamentoDinamicoServiceTests
{
    private readonly OrcamentoDinamicoService _sut = new();
    private static readonly DateOnly Hoje = DataLocalHelper.Hoje();

    private static RegistroDiario CriarRegistro(DateOnly data, decimal entradas = 0m, decimal saidas = 0m) => new()
    {
        Id = Guid.NewGuid(),
        ClienteId = Guid.NewGuid(),
        ContaBancariaId = Guid.NewGuid(),
        Data = data,
        Entradas = entradas > 0 ? new List<ItemFinanceiro> { new() { Descricao = "Receita", Valor = entradas } } : new(),
        // TipoCusto = "CustoVariavel": gastoVariavelAtual agora filtra só por isso (antes somava
        // todo gasto operacional, inclusive fixo — contando compromissosFixos duas vezes).
        Saidas = saidas > 0 ? new List<ItemFinanceiroSaida> { new() { Descricao = "Despesa", Valor = saidas, Categoria = "Geral", TipoCusto = "CustoVariavel" } } : new(),
        ContasReceber = new(),
        ContasPagar = new(),
        CriadoEm = DateTime.UtcNow,
        SalvoEm = DateTime.UtcNow,
    };

    [Fact]
    public void Calcular_SemReceitaHistorica_RetornaTudoZeradoENaoUltrapassado()
    {
        var resultado = _sut.Calcular(new List<RegistroDiario>(), new List<ContaRecorrente>(), new List<MetaAnual>());

        Assert.Equal(0m, resultado.ReceitaEsperada);
        Assert.Equal(0m, resultado.CompromissosFixos);
        Assert.Equal(0m, resultado.AporteNecessario);
        Assert.Equal(0m, resultado.SaldoLivre);
        Assert.False(resultado.Ultrapassado);
        Assert.Equal(0m, resultado.PercentualUtilizado);
    }

    [Fact]
    public void Calcular_ComReceitaCompromissosEAporteDeMeta_CalculaSaldoLivreEPercentual()
    {
        var registros = new List<RegistroDiario>
        {
            CriarRegistro(Hoje.AddMonths(-1), entradas: 5000m),
            CriarRegistro(Hoje.AddMonths(-2), entradas: 5000m),
            CriarRegistro(Hoje.AddMonths(-3), entradas: 5000m),
        };

        var registroComPagarEGasto = CriarRegistro(Hoje, saidas: 1000m);
        registroComPagarEGasto.ContasPagar.Add(new ContaProvisionada
        {
            Descricao = "Fornecedor", Valor = 800m, Pago = false,
            DataVencimento = new DateOnly(Hoje.Year, Hoje.Month, Math.Min(20, DateTime.DaysInMonth(Hoje.Year, Hoje.Month))),
        });
        registros.Add(registroComPagarEGasto);

        var recorrencia = new ContaRecorrente
        {
            Id = Guid.NewGuid(), ClienteId = Guid.NewGuid(), Descricao = "Assinatura", Valor = 200m,
            Tipo = "Pagar", Ativo = true, Periodicidade = "Mensal", DataInicio = new DateOnly(Hoje.Year - 1, Hoje.Month, 5),
            CriadoEm = DateTime.UtcNow,
        };

        var meta = new MetaAnual
        {
            Id = Guid.NewGuid(), ClienteId = Guid.NewGuid(), ModoMeta = "metodo",
            ValorSonho = 120000m, PrazoAnos = 5, TaxaRetorno = 12m, TotalInvestido = 20000m,
            AtualizadoEm = DateTime.UtcNow, CriadoEm = DateTime.UtcNow,
        };

        var resultado = _sut.Calcular(registros, new List<ContaRecorrente> { recorrencia }, new List<MetaAnual> { meta });

        Assert.Equal(5000m, resultado.ReceitaEsperada);
        Assert.Equal(1000m, resultado.CompromissosFixos); // 800 (a pagar) + 200 (recorrência)
        Assert.Equal(1054.91m, resultado.AporteNecessario);
        Assert.Equal(2945.09m, resultado.SaldoLivre); // 5000 - 1000 - 1054.91
        Assert.Equal(1000m, resultado.GastoVariavelAtual);
        Assert.False(resultado.Ultrapassado);
        Assert.Equal(34.0m, resultado.PercentualUtilizado);
    }

    [Fact]
    public void Calcular_ComGastoVariavelAcimaDoSaldoLivre_MarcaUltrapassado()
    {
        var registros = new List<RegistroDiario>
        {
            CriarRegistro(Hoje.AddMonths(-1), entradas: 1000m),
            CriarRegistro(Hoje, saidas: 1500m),
        };

        var resultado = _sut.Calcular(registros, new List<ContaRecorrente>(), new List<MetaAnual>());

        Assert.Equal(1000m, resultado.ReceitaEsperada);
        Assert.Equal(0m, resultado.CompromissosFixos);
        Assert.Equal(1000m, resultado.SaldoLivre);
        Assert.Equal(1500m, resultado.GastoVariavelAtual);
        Assert.True(resultado.Ultrapassado);
        Assert.Equal(150.0m, resultado.PercentualUtilizado);
    }

    // Money Vision: "números que se contradizem" (item 1) — gastoVariavelAtual tinha que ser só o
    // gasto VARIÁVEL do mês, nunca o gasto fixo também (que já é contado em compromissosFixos).
    [Fact]
    public void Calcular_ComGastoFixoEVariavelNoMes_GastoVariavelAtualContaSoOVariavel()
    {
        var registros = new List<RegistroDiario>
        {
            CriarRegistro(Hoje.AddMonths(-1), entradas: 1000m),
        };
        var registroDoMes = new RegistroDiario
        {
            Id = Guid.NewGuid(), ClienteId = Guid.NewGuid(), ContaBancariaId = Guid.NewGuid(), Data = Hoje,
            Entradas = new(), ContasReceber = new(), ContasPagar = new(),
            Saidas = new()
            {
                new ItemFinanceiroSaida { Descricao = "Aluguel", Valor = 2000m, Categoria = "Aluguel", TipoCusto = "CustoFixo" },
                new ItemFinanceiroSaida { Descricao = "Mercado", Valor = 300m, Categoria = "Mercado", TipoCusto = "CustoVariavel" },
            },
            CriadoEm = DateTime.UtcNow, SalvoEm = DateTime.UtcNow,
        };
        registros.Add(registroDoMes);

        var resultado = _sut.Calcular(registros, new List<ContaRecorrente>(), new List<MetaAnual>());

        Assert.Equal(300m, resultado.GastoVariavelAtual);
    }

    [Fact]
    public void Calcular_CompromissosFixosSozinhosExcedemReceitaEsperada_MarcaUltrapassado()
    {
        // Compromissos fixos (sem nenhum gasto variável ainda) já consomem mais que a receita
        // esperada — saldoLivre fica negativo. Isso já é "sem margem" por definição, mesmo que
        // GastoVariavelAtual seja zero.
        var registros = new List<RegistroDiario>
        {
            CriarRegistro(Hoje.AddMonths(-1), entradas: 1000m),
        };
        var registroComPagar = CriarRegistro(Hoje);
        registroComPagar.ContasPagar.Add(new ContaProvisionada
        {
            Descricao = "Fornecedor", Valor = 1500m, Pago = false,
            DataVencimento = new DateOnly(Hoje.Year, Hoje.Month, Math.Min(20, DateTime.DaysInMonth(Hoje.Year, Hoje.Month))),
        });
        registros.Add(registroComPagar);

        var resultado = _sut.Calcular(registros, new List<ContaRecorrente>(), new List<MetaAnual>());

        Assert.Equal(1000m, resultado.ReceitaEsperada);
        Assert.Equal(1500m, resultado.CompromissosFixos);
        Assert.Equal(-500m, resultado.SaldoLivre);
        Assert.Equal(0m, resultado.GastoVariavelAtual);
        Assert.True(resultado.Ultrapassado);
    }

    [Fact]
    public void Calcular_IgnoraMetasSemModoMetodo()
    {
        var metaSimples = new MetaAnual
        {
            Id = Guid.NewGuid(), ClienteId = Guid.NewGuid(), ModoMeta = "simples",
            ValorSonho = 50000m, PrazoAnos = 3, TaxaRetorno = 10m,
            AtualizadoEm = DateTime.UtcNow, CriadoEm = DateTime.UtcNow,
        };

        var resultado = _sut.Calcular(new List<RegistroDiario>(), new List<ContaRecorrente>(), new List<MetaAnual> { metaSimples });

        Assert.Equal(0m, resultado.AporteNecessario);
    }

    // Fase 5.4: meta já conquistada não precisa mais de aporte nenhum — some de "Aporte p/ metas".
    [Fact]
    public void Calcular_IgnoraMetasConquistadas()
    {
        var metaConquistada = new MetaAnual
        {
            Id = Guid.NewGuid(), ClienteId = Guid.NewGuid(), ModoMeta = "metodo", Status = "Conquistada",
            ValorSonho = 50000m, PrazoAnos = 3, TaxaRetorno = 10m,
            AtualizadoEm = DateTime.UtcNow, CriadoEm = DateTime.UtcNow,
        };

        var resultado = _sut.Calcular(new List<RegistroDiario>(), new List<ContaRecorrente>(), new List<MetaAnual> { metaConquistada });

        Assert.Equal(0m, resultado.AporteNecessario);
    }

    [Fact]
    public void Calcular_IgnoraRegistrosExcluidos()
    {
        var excluido = CriarRegistro(Hoje.AddMonths(-1), entradas: 5000m);
        excluido.Excluido = true;

        var resultado = _sut.Calcular(new List<RegistroDiario> { excluido }, new List<ContaRecorrente>(), new List<MetaAnual>());

        Assert.Equal(0m, resultado.ReceitaEsperada);
    }

    [Fact]
    public void Calcular_IgnoraTransferenciasNaReceitaEsperadaENoGastoVariavel()
    {
        var mesComReceitaReal = CriarRegistro(Hoje.AddMonths(-1), entradas: 5000m);
        // Resgate de investimento: entra como Entrada, mas não é receita de negócio.
        mesComReceitaReal.Entradas.Add(new ItemFinanceiro { Descricao = "Resgate", Valor = 9000m, Categoria = "Transferência", TipoCusto = "Transferencia" });

        var mesAtual = CriarRegistro(Hoje);
        mesAtual.Saidas.Add(new ItemFinanceiroSaida { Descricao = "Aporte", Valor = 3000m, Categoria = "Transferência", TipoCusto = "Transferencia" });

        var resultado = _sut.Calcular(new List<RegistroDiario> { mesComReceitaReal, mesAtual }, new List<ContaRecorrente>(), new List<MetaAnual>());

        Assert.Equal(5000m, resultado.ReceitaEsperada);
        Assert.Equal(0m, resultado.GastoVariavelAtual);
    }

    // Item 1.4: poucas contas formalmente cadastradas não pode subestimar os compromissos fixos
    // quando o histórico real de despesas CustoFixo dos últimos 3 meses é bem maior.
    [Fact]
    public void Calcular_SemContasCadastradasMasComHistoricoDeDespesaFixa_UsaAMediaHistorica()
    {
        var registros = new List<RegistroDiario>();
        foreach (var (mesesAtras, valor) in new[] { (1, 2800m), (2, 3200m), (3, 3000m) })
        {
            var reg = CriarRegistro(Hoje.AddMonths(-mesesAtras), entradas: 5000m);
            reg.Saidas.Add(new ItemFinanceiroSaida { Descricao = "Aluguel", Valor = valor, Categoria = "Aluguel", TipoCusto = "CustoFixo" });
            registros.Add(reg);
        }
        // Mês atual: só uma única conta a pagar cadastrada de R$60 — bem menor que o histórico real.
        var registroAtual = CriarRegistro(Hoje);
        registroAtual.ContasPagar.Add(new ContaProvisionada { Descricao = "Internet", Valor = 60m, Pago = false, DataVencimento = Hoje });
        registros.Add(registroAtual);

        var resultado = _sut.Calcular(registros, new List<ContaRecorrente>(), new List<MetaAnual>());

        // Média de 2800/3200/3000 = 3000, bem maior que os R$60 cadastrados.
        Assert.Equal(3000m, resultado.CompromissosFixos);
    }
}
