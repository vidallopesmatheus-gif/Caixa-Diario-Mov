using System.ComponentModel.DataAnnotations;

namespace CaixaDiario.API.DTOs.FaturasCartao;

/// <summary>
/// Money Vision ("Pagar fatura criou entrada sem saída"): transferência que já chegou no cartão e
/// ainda não abate nenhuma fatura — a tela oferece "Vincular o pagamento de 05/10" antes de pagar de novo.
/// </summary>
public class PagamentoExistenteDto
{
    public Guid LancamentoId { get; set; }
    public DateOnly Data { get; set; }
    public decimal Valor { get; set; }
    public string Descricao { get; set; } = string.Empty;
}

/// <summary>Entrada de pagamento no cartão cujo lado da conta de origem não existe mais.</summary>
public class PagamentoSemOrigemDto
{
    public Guid PagamentoId { get; set; }
    public DateOnly Data { get; set; }
    public decimal Valor { get; set; }
}

public class VincularPagamentoExistenteDto
{
    // Fatura real — null só pro grupo "virtual", identificado pela Competencia.
    public Guid? FaturaId { get; set; }
    [Required] public string Competencia { get; set; } = string.Empty;
    [Required] public Guid LancamentoId { get; set; }
    [Required] public DateOnly Data { get; set; }
}

public class InformarOrigemPagamentoDto
{
    [Required] public Guid ContaOrigemId { get; set; }
}

public class JuntarFaturasDto
{
    [Required] public Guid FaturaMantidaId { get; set; }
    [Required] public Guid FaturaRemovidaId { get; set; }
}

public class DefinirBancoFaturaDto
{
    // Fatura real; null pra fatura virtual (compras sem fatura), identificada pela Competencia.
    public Guid? FaturaId { get; set; }
    public string Competencia { get; set; } = string.Empty;
    [Required] public string Banco { get; set; } = string.Empty;
}
