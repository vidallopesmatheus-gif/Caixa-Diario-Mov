using CaixaDiario.API.DTOs.OrcamentoDinamico;
using CaixaDiario.API.Models;

namespace CaixaDiario.API.Services;

public class OrcamentoDinamicoService : IOrcamentoDinamicoService
{
    public OrcamentoDinamicoDto Calcular(
        List<RegistroDiario> registros,
        List<ContaRecorrente> recorrentes,
        List<MetaAnual> metas)
    {
        var hoje = DataLocalHelper.Hoje();
        var anoAtual = hoje.Year;
        var mesAtual = hoje.Month;
        var diasNoMes = DateTime.DaysInMonth(anoAtual, mesAtual);

        var registrosValidos = registros.Where(r => !r.Excluido).ToList();

        // Receita esperada = média dos últimos 3 meses
        // (transferências entre contas e rendimento não contam como receita)
        var receitasMeses = Enumerable.Range(1, 3)
            .Select(i => hoje.AddMonths(-i))
            .Select(m => registrosValidos
                .Where(r => r.Data.Year == m.Year && r.Data.Month == m.Month)
                .SelectMany(r => r.Entradas).Where(e => LancamentoFiltro.EhOperacional(e.TipoCusto)).Sum(e => e.Valor))
            .Where(v => v > 0)
            .ToList();
        var receitaEsperada = receitasMeses.Count > 0 ? receitasMeses.Average() : 0m;

        // Compromissos fixos = contas a pagar não pagas com vencimento neste mês + recorrências "Pagar"
        var contasPagarMes = registrosValidos
            .SelectMany(r => r.ContasPagar)
            .Where(c => !c.Pago
                && c.DataVencimento.HasValue
                && c.DataVencimento.Value.Year == anoAtual
                && c.DataVencimento.Value.Month == mesAtual)
            .Sum(c => c.Valor);

        decimal recorrenciasPagar = 0m;
        for (int d = 1; d <= diasNoMes; d++)
        {
            var dia = new DateOnly(anoAtual, mesAtual, d);
            recorrenciasPagar += recorrentes
                .Where(r => r.Tipo == "Pagar" && r.Ativo && RecorrenciaService.OcorreEm(r, dia))
                .Sum(r => r.Valor);
        }

        // Item 1.4: só contas a pagar formalmente cadastradas subestimava muito os compromissos
        // fixos reais (ex.: despesa recorrente que o cliente sempre lança manualmente, sem nunca
        // ter cadastrado como ContaRecorrente). A média das despesas fixas (CustoFixo) dos últimos
        // 3 meses captura esse padrão real — usa o maior dos dois, nunca soma (senão duplicaria a
        // mesma despesa já contada nas contas cadastradas). Parcelas de cartão/financiamento
        // (Fases 4/6, ainda não implementadas) entrarão aqui quando essas telas existirem.
        var despesaFixaMeses = Enumerable.Range(1, 3)
            .Select(i => hoje.AddMonths(-i))
            .Select(m => registrosValidos
                .Where(r => r.Data.Year == m.Year && r.Data.Month == m.Month)
                .SelectMany(r => r.Saidas).Where(s => s.TipoCusto == "CustoFixo").Sum(s => s.Valor))
            .Where(v => v > 0)
            .ToList();
        var despesaFixaMedia = despesaFixaMeses.Count > 0 ? despesaFixaMeses.Average() : 0m;

        var compromissosFixos = Math.Max(contasPagarMes + recorrenciasPagar, despesaFixaMedia);

        // Aporte necessário = soma de todas as metas ativas — metas já conquistadas (Fase 5) não
        // precisam mais de aporte nenhum, saem daqui e do "Ritmo da Meta".
        var aporteNecessario = metas
            .Where(m => m.ModoMeta == "metodo" && m.ValorSonho > 0 && m.PrazoAnos > 0 && m.TaxaRetorno > 0
                && m.Status != "Conquistada")
            .Sum(m => CalcularAporteMensal(m));

        var saldoLivre = receitaEsperada - compromissosFixos - aporteNecessario;

        // Money Vision: "números que se contradizem" (item 1) — isto tinha que ser só o gasto
        // VARIÁVEL (o nome do campo já diz), mas somava TODO gasto operacional, inclusive fixo —
        // que já está contado em compromissosFixos acima. Contava o mesmo custo fixo duas vezes
        // (uma aqui, outra em compromissosFixos) e fazia "gasto variável atual" bater com o gasto
        // TOTAL do mês em vez do variável (ver IndicadoresDecisaoDto.CustoVariavel, a mesma fonte).
        var gastoVariavelAtual = registrosValidos
            .Where(r => r.Data.Year == anoAtual && r.Data.Month == mesAtual)
            .SelectMany(r => r.Saidas).Where(s => s.TipoCusto == "CustoVariavel").Sum(s => s.Valor);

        // Compromissos fixos + aportes sozinhos já excedem a receita esperada (saldoLivre < 0) —
        // não sobra orçamento nenhum pra gasto variável, então já está ultrapassado por definição,
        // mesmo com gastoVariavelAtual = 0. Sem isso, "sem margem" aparecia como "dentro do limite".
        // saldoLivre == 0 exato (ex.: sem nenhum dado histórico ainda) não conta como ultrapassado.
        var ultrapassado = saldoLivre < 0 || gastoVariavelAtual > saldoLivre;
        var percentualUtilizado = saldoLivre > 0
            ? Math.Round(gastoVariavelAtual / saldoLivre * 100m, 1)
            : 0m;

        return new OrcamentoDinamicoDto
        {
            ReceitaEsperada     = Math.Round(receitaEsperada, 2),
            CompromissosFixos   = Math.Round(compromissosFixos, 2),
            AporteNecessario    = Math.Round(aporteNecessario, 2),
            SaldoLivre          = Math.Round(saldoLivre, 2),
            GastoVariavelAtual  = Math.Round(gastoVariavelAtual, 2),
            Ultrapassado        = ultrapassado,
            PercentualUtilizado = percentualUtilizado,
        };
    }

    private static decimal CalcularAporteMensal(MetaAnual meta)
    {
        if (meta.ValorSonho <= 0 || meta.PrazoAnos <= 0 || meta.TaxaRetorno <= 0) return 0m;
        var n = meta.PrazoAnos * 12;
        var i = Math.Pow(1 + (double)meta.TaxaRetorno / 100, 1.0 / 12) - 1;
        var fvAtual = (double)meta.TotalInvestido * Math.Pow(1 + i, n);
        var fvNecessario = (double)meta.ValorSonho - fvAtual;
        if (fvNecessario <= 0) return 0m;
        return (decimal)((fvNecessario * i) / (Math.Pow(1 + i, n) - 1));
    }
}
