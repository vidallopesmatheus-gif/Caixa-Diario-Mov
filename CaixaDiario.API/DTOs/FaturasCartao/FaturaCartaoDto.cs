namespace CaixaDiario.API.DTOs.FaturasCartao;

public class FaturaCartaoDto
{
    // Id da Fatura real (Models/Fatura.cs). Null só pra compras sem FaturaId (parcelas lançadas
    // direto no cartão antes do Bloco 4) — essas continuam agrupadas pela competência inferida.
    public Guid? Id { get; set; }
    // Emissor (ex.: "Nubank", "Itaú") — null no grupo "virtual" (sem Fatura real).
    public string? Banco { get; set; }
    // "yyyy-MM" — identifica a fatura pro resto do fluxo (ver PagamentoFatura.Competencia).
    public string Competencia { get; set; } = string.Empty;
    public DateOnly DataFechamento { get; set; }
    public DateOnly DataVencimento { get; set; }
    public decimal ValorTotal { get; set; }
    public decimal ValorPago { get; set; }
    public decimal SaldoDevedor { get; set; }
    public int QuantidadeCompras { get; set; }
    // Estornos/créditos que vieram no arquivo da fatura — já descontados de ValorTotal.
    public int QuantidadeEstornos { get; set; }
    public decimal ValorEstornos { get; set; }
    // "Aberta" (ciclo ainda não fechou) | "Fechada" (fechou, nada pago) | "Parcial" (pago < total) | "Paga"
    public string Status { get; set; } = string.Empty;
    // Transferências pro cartão no ciclo (fechamento → vencimento + 10 dias), com valor parecido e
    // ainda sem fatura — a tela oferece vincular antes de criar um pagamento novo.
    public List<PagamentoExistenteDto> PagamentosExistentes { get; set; } = new();
    // Pagamentos que entraram no cartão sem sair de conta nenhuma — não abatem a fatura.
    public List<PagamentoSemOrigemDto> PagamentosSemOrigem { get; set; } = new();
}
