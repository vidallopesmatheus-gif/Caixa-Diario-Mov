using CaixaDiario.API.DTOs.FaturasCartao;
using CaixaDiario.API.Models;

namespace CaixaDiario.API.Services;

public interface IFaturaCartaoService
{
    Task<List<FaturaCartaoDto>> ListarFaturasAsync(Guid contaCartaoId, Guid usuarioLogadoId, string perfil);
    // Cartão (Bloco 2): valores de "banco" já usados por este cliente — alimenta o combobox
    // editável da importação ("Nubank, C6, Itaú..."; digitar um nome novo "cria" o emissor).
    Task<List<string>> ListarBancosAsync(Guid contaCartaoId, Guid usuarioLogadoId, string perfil);
    Task<FaturaCartaoDto?> SugerirFaturaAsync(Guid contaCartaoId, decimal valor, DateOnly data, Guid usuarioLogadoId, string perfil);
    Task<PagamentoFaturaDto> VincularPagamentoAsync(VincularPagamentoFaturaDto dto, Guid usuarioLogadoId, string perfil);
    Task<PagamentoFaturaDto> PagarFaturaAsync(Guid contaCartaoId, PagarFaturaDto dto, Guid usuarioLogadoId, string perfil);
    Task DesvincularPagamentoAsync(Guid id, Guid usuarioLogadoId, string perfil);
    // Money Vision ("Pagar fatura criou entrada sem saída"): liga à fatura uma transferência que já
    // chegou no cartão, sem criar lançamento.
    Task<PagamentoFaturaDto> VincularPagamentoExistenteAsync(
        Guid contaCartaoId, VincularPagamentoExistenteDto dto, Guid usuarioLogadoId, string perfil);
    // Pagamento sem origem: aponta a conta de onde o dinheiro saiu (reaproveita a saída que já está
    // lá com o mesmo valor, ou cria).
    Task<PagamentoFaturaDto> InformarOrigemPagamentoAsync(
        Guid pagamentoId, InformarOrigemPagamentoDto dto, Guid usuarioLogadoId, string perfil);
    // Os dois lados de um pagamento são um evento só: excluir um exclui o outro. False se o
    // pagamento não existe mais.
    Task<bool> ExcluirPagamentoAsync(Guid pagamentoId, Guid usuarioLogadoId, string perfil);
    Task JuntarFaturasAsync(Guid contaCartaoId, JuntarFaturasDto dto, Guid usuarioLogadoId, string perfil);
    // Uso interno (migração): sem checagem de acesso.
    Task MesclarFaturasAsync(Guid contaCartaoId, Guid faturaMantidaId, Guid faturaRemovidaId);
    Task<List<PagamentoFatura>> ListarPagamentosSemOrigemAsync(Guid contaCartaoId);
    // Reata a origem quando a saída ainda está lá (perdeu só a marca); senão remove a entrada no
    // cartão. Retorna true se reatou.
    Task<bool> RepararPagamentoSemOrigemAsync(PagamentoFatura pagamento);
    // Vincula cada transferência pro cartão ainda solta à fatura que a regra do vencimento escolher.
    Task<List<Guid>> AutoVincularPagamentosAsync(Guid contaCartaoId);
    // Pagamento em fatura de outro ciclo vai pra fatura certa (sem confirmar: só lista).
    Task<List<(PagamentoFatura Pagamento, string De, string Para)>> ReapontarPagamentosAsync(Guid contaCartaoId, bool confirmar);
    Task DefinirBancoAsync(Guid contaCartaoId, DefinirBancoFaturaDto dto, Guid usuarioLogadoId, string perfil);
    // Item 5 (Money Vision "pagamento não abate"): acha e vincula automaticamente uma transferência
    // já existente pro cartão que paga esta fatura (chamado depois de toda importação de fatura
    // real). Retorna true se vinculou. Nunca cria lançamento novo, nunca decide se for ambíguo.
    Task<bool> AutoVincularPagamentoPorTransferenciaAsync(Guid contaCartaoId, Guid faturaId);
    // Item 5 (Money Vision "parcelamentos que já existem não aparecem"): "Procurar parcelamentos"
    // — varre compras já importadas antes da detecção existir e liga cada uma a um Parcelamento,
    // gerando as parcelas futuras como previstas (mesmo efeito de uma importação nova).
    Task<DeteccaoRetroativaParcelamentoResultDto> DetectarParcelamentosRetroativamenteAsync(
        Guid contaCartaoId, Guid usuarioLogadoId, string perfil);
    // origemMetaId: só preenchido internamente por MetaService.ConquistarAsync (forma Cartão) —
    // nunca vem de fora pelo DTO público (mesmo motivo de ContaProvisionadaService.CriarAsync).
    // Retorna o Id do Parcelamento criado.
    Task<Guid> LancarComprasParceladaAsync(
        Guid contaCartaoId, Guid usuarioLogadoId, string perfil, LancarCompraParceladaDto dto, Guid? origemMetaId = null);
}
