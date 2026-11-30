using CaixaDiario.API.DTOs.FaturasCartao;
using CaixaDiario.API.Responses;
using CaixaDiario.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CaixaDiario.API.Controllers;

[ApiController]
[Route("api/faturas-cartao")]
[Authorize]
public class FaturasCartaoController : ControllerBase
{
    private readonly IFaturaCartaoService _service;

    public FaturasCartaoController(IFaturaCartaoService service) => _service = service;

    private Guid ObterUsuarioId() => Guid.Parse(User.FindFirst("id")!.Value);
    private string ObterPerfil() => User.FindFirst("perfil")!.Value;

    [HttpGet("{contaCartaoId:guid}")]
    public async Task<IActionResult> Listar(Guid contaCartaoId)
    {
        var faturas = await _service.ListarFaturasAsync(contaCartaoId, ObterUsuarioId(), ObterPerfil());
        return Ok(new ApiResponse<List<FaturaCartaoDto>> { Dados = faturas });
    }

    [HttpGet("{contaCartaoId:guid}/bancos")]
    public async Task<IActionResult> ListarBancos(Guid contaCartaoId)
    {
        var bancos = await _service.ListarBancosAsync(contaCartaoId, ObterUsuarioId(), ObterPerfil());
        return Ok(new ApiResponse<List<string>> { Dados = bancos });
    }

    [HttpGet("{contaCartaoId:guid}/sugestao")]
    public async Task<IActionResult> Sugerir(Guid contaCartaoId, [FromQuery] decimal valor, [FromQuery] DateOnly data)
    {
        var sugestao = await _service.SugerirFaturaAsync(contaCartaoId, valor, data, ObterUsuarioId(), ObterPerfil());
        return Ok(new ApiResponse<FaturaCartaoDto?> { Dados = sugestao });
    }

    [HttpPost("vincular-pagamento")]
    public async Task<IActionResult> VincularPagamento([FromBody] VincularPagamentoFaturaDto dto)
    {
        var criado = await _service.VincularPagamentoAsync(dto, ObterUsuarioId(), ObterPerfil());
        return Ok(new ApiResponse<PagamentoFaturaDto> { Dados = criado });
    }

    [HttpPost("{contaCartaoId:guid}/pagar")]
    public async Task<IActionResult> Pagar(Guid contaCartaoId, [FromBody] PagarFaturaDto dto)
    {
        var criado = await _service.PagarFaturaAsync(contaCartaoId, dto, ObterUsuarioId(), ObterPerfil());
        return Ok(new ApiResponse<PagamentoFaturaDto> { Dados = criado });
    }

    [HttpPost("{contaCartaoId:guid}/vincular-existente")]
    public async Task<IActionResult> VincularExistente(Guid contaCartaoId, [FromBody] VincularPagamentoExistenteDto dto)
    {
        var criado = await _service.VincularPagamentoExistenteAsync(contaCartaoId, dto, ObterUsuarioId(), ObterPerfil());
        return Ok(new ApiResponse<PagamentoFaturaDto> { Dados = criado });
    }

    [HttpPost("pagamentos/{id:guid}/origem")]
    public async Task<IActionResult> InformarOrigem(Guid id, [FromBody] InformarOrigemPagamentoDto dto)
    {
        var pagamento = await _service.InformarOrigemPagamentoAsync(id, dto, ObterUsuarioId(), ObterPerfil());
        return Ok(new ApiResponse<PagamentoFaturaDto> { Dados = pagamento });
    }

    [HttpPost("{contaCartaoId:guid}/juntar")]
    public async Task<IActionResult> Juntar(Guid contaCartaoId, [FromBody] JuntarFaturasDto dto)
    {
        await _service.JuntarFaturasAsync(contaCartaoId, dto, ObterUsuarioId(), ObterPerfil());
        return Ok(new ApiResponse<object> { Dados = null });
    }

    [HttpPost("{contaCartaoId:guid}/definir-banco")]
    public async Task<IActionResult> DefinirBanco(Guid contaCartaoId, [FromBody] DefinirBancoFaturaDto dto)
    {
        await _service.DefinirBancoAsync(contaCartaoId, dto, ObterUsuarioId(), ObterPerfil());
        return Ok(new ApiResponse<object> { Dados = null });
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> DesvincularPagamento(Guid id)
    {
        await _service.DesvincularPagamentoAsync(id, ObterUsuarioId(), ObterPerfil());
        return Ok(new ApiResponse<object> { Dados = null });
    }

    [HttpPost("{contaCartaoId:guid}/lancar-parcelado")]
    public async Task<IActionResult> LancarParcelado(Guid contaCartaoId, [FromBody] LancarCompraParceladaDto dto)
    {
        await _service.LancarComprasParceladaAsync(contaCartaoId, ObterUsuarioId(), ObterPerfil(), dto);
        return Ok(new ApiResponse<object> { Dados = null });
    }

    // Item 5 (Money Vision "parcelamentos que já existem não aparecem"): "Procurar parcelamentos".
    [HttpPost("{contaCartaoId:guid}/procurar-parcelamentos")]
    public async Task<IActionResult> ProcurarParcelamentos(Guid contaCartaoId)
    {
        var resultado = await _service.DetectarParcelamentosRetroativamenteAsync(contaCartaoId, ObterUsuarioId(), ObterPerfil());
        return Ok(new ApiResponse<DeteccaoRetroativaParcelamentoResultDto> { Dados = resultado });
    }
}
