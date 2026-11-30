namespace CaixaDiario.API.DTOs.Admin;

// Money Vision: "fatura do C6 dividida em duas + pagamentos não vinculados" (item 3) — migração
// de reparo: mescla faturas duplicadas (mesmo banco + competência + conta) e tenta vincular
// automaticamente um pagamento (transferência) já existente que bate com cada fatura ainda aberta.
public class FaturaMescladaDto
{
    public Guid ClienteId { get; set; }
    public Guid ContaBancariaId { get; set; }
    public string Banco { get; set; } = string.Empty;
    public string Competencia { get; set; } = string.Empty;
    public Guid FaturaMantidaId { get; set; }
    public Guid FaturaRemovidaId { get; set; }
}

// Pagamento que entrou no cartão sem sair de conta nenhuma (ver FaturaCartaoService.SemOrigemAsync).
public class PagamentoSemOrigemCorrigidoDto
{
    public Guid ClienteId { get; set; }
    public Guid ContaCartaoId { get; set; }
    public Guid PagamentoId { get; set; }
    public DateOnly Data { get; set; }
    public decimal Valor { get; set; }
    public string Competencia { get; set; } = string.Empty;
    public Guid ContaOrigemId { get; set; }
    public string ContaOrigem { get; set; } = string.Empty;
    // null no relatório; quando confirmado, "Reatado" (a saída estava solta numa conta) ou o aviso
    // de que falta o usuário dizer de onde saiu.
    public string? Acao { get; set; }
}

public class PagamentoReapontadoDto
{
    public Guid ClienteId { get; set; }
    public Guid PagamentoId { get; set; }
    public DateOnly Data { get; set; }
    public decimal Valor { get; set; }
    public string De { get; set; } = string.Empty;   // ex.: "Nubank 2026-09"
    public string Para { get; set; } = string.Empty; // ex.: "Nubank 2026-11"
}

public class EstornoAtribuidoDto
{
    public Guid ClienteId { get; set; }
    public Guid ContaCartaoId { get; set; }
    public DateOnly Data { get; set; }
    public string Descricao { get; set; } = string.Empty;
    public decimal Valor { get; set; }
    public Guid FaturaId { get; set; }
}

public class CorrigirFaturasResultDto
{
    // false = só relatório, nada foi gravado; true = faturas já mescladas e pagamentos já vinculados.
    public bool Confirmado { get; set; }
    public int FaturasMescladas { get; set; }
    public int PagamentosVinculados { get; set; }
    public List<FaturaMescladaDto> Mesclagens { get; set; } = new();
    public List<PagamentoSemOrigemCorrigidoDto> PagamentosSemOrigem { get; set; } = new();
    public List<PagamentoReapontadoDto> PagamentosReapontados { get; set; } = new();
    public List<EstornoAtribuidoDto> EstornosAtribuidos { get; set; } = new();
}
