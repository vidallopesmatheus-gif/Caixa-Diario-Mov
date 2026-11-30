namespace CaixaDiario.API.DTOs.Importacao;

/// <summary>
/// Money Vision ("parcelas somem quando o 'Até o dia' é anterior à data da parcela"): linha do
/// arquivo que não entra, com o motivo — a tela nunca mais mostra só uma mensagem genérica.
/// </summary>
public class LinhaDescartadaDto
{
    public const string ForaDoPeriodo = "ForaDoPeriodo";
    public const string Duplicata = "Duplicata";
    public const string PeriodoConferido = "PeriodoConferido";

    // Data da linha no arquivo (para parcela, a data da compra).
    public DateOnly Data { get; set; }
    public string Descricao { get; set; } = string.Empty;
    // Com sinal: entrada positiva, saída negativa.
    public decimal Valor { get; set; }
    public string Motivo { get; set; } = string.Empty;
    // Ex.: "já importada: \"Uber\" em 29/10/2026", "fora do período 29/09/2026–23/10/2026".
    public string Detalhe { get; set; } = string.Empty;
}
