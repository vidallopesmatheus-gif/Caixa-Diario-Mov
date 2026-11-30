import { apiFetch } from './client'
import type { ApiResponse } from '../types'

export interface FaturaCartao {
  // Id da Fatura real (Bloco 1/4) — null só no grupo "virtual" (parcelas lançadas direto no
  // cartão, ainda sem fatura real; identificado só pela competencia).
  id: string | null
  banco: string | null
  competencia: string // "yyyy-MM"
  dataFechamento: string
  dataVencimento: string
  valorTotal: number
  valorPago: number
  saldoDevedor: number
  quantidadeCompras: number
  // Estornos/créditos do arquivo da fatura — já descontados de valorTotal.
  quantidadeEstornos: number
  valorEstornos: number
  status: 'Aberta' | 'Fechada' | 'Parcial' | 'Paga'
  // Transferências que já chegaram no cartão no ciclo da fatura, com valor parecido — oferecer
  // "Vincular o pagamento de 05/10" antes de pagar de novo.
  pagamentosExistentes: PagamentoExistente[]
  // Entraram no cartão sem sair de conta nenhuma — não abatem a fatura.
  pagamentosSemOrigem: PagamentoSemOrigem[]
}

export interface PagamentoExistente {
  lancamentoId: string
  data: string
  valor: number
  descricao: string
}

export interface PagamentoSemOrigem {
  pagamentoId: string
  data: string
  valor: number
}

export interface PagamentoFatura {
  id: string
  contaCartaoId: string
  contaCartaoNome: string
  contaOrigemId: string
  contaOrigemNome: string
  competencia: string
  faturaId: string | null
  valorPago: number
  data: string
  criadoEm: string
}

// eslint-disable-next-line @typescript-eslint/no-explicit-any
function mapFatura(raw: any): FaturaCartao {
  return {
    id: raw.id ?? null,
    banco: raw.banco ?? null,
    competencia: raw.competencia,
    dataFechamento: raw.dataFechamento,
    dataVencimento: raw.dataVencimento,
    valorTotal: raw.valorTotal ?? 0,
    valorPago: raw.valorPago ?? 0,
    saldoDevedor: raw.saldoDevedor ?? 0,
    quantidadeCompras: raw.quantidadeCompras ?? 0,
    quantidadeEstornos: raw.quantidadeEstornos ?? 0,
    valorEstornos: raw.valorEstornos ?? 0,
    status: raw.status,
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    pagamentosExistentes: (raw.pagamentosExistentes ?? []).map((p: any) => ({
      lancamentoId: p.lancamentoId, data: p.data, valor: p.valor ?? 0, descricao: p.descricao ?? '',
    })),
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    pagamentosSemOrigem: (raw.pagamentosSemOrigem ?? []).map((p: any) => ({
      pagamentoId: p.pagamentoId, data: p.data, valor: p.valor ?? 0,
    })),
  }
}

// eslint-disable-next-line @typescript-eslint/no-explicit-any
function mapPagamento(raw: any): PagamentoFatura {
  return {
    id: raw.id,
    contaCartaoId: raw.contaCartaoId,
    contaCartaoNome: raw.contaCartaoNome ?? '',
    contaOrigemId: raw.contaOrigemId,
    contaOrigemNome: raw.contaOrigemNome ?? '',
    competencia: raw.competencia,
    faturaId: raw.faturaId ?? null,
    valorPago: raw.valorPago ?? 0,
    data: raw.data,
    criadoEm: raw.criadoEm,
  }
}

export const listarFaturasCartao = async (contaCartaoId: string): Promise<FaturaCartao[]> => {
  const res = await apiFetch<ApiResponse<unknown[]>>(`/api/faturas-cartao/${contaCartaoId}`)
  return (res.dados ?? []).map(mapFatura)
}

// Cartão (Bloco 2): bancos já usados por este cliente — alimenta o combobox editável da
// importação ("Nubank, C6, Itaú..."; digitar um nome novo "cria" o emissor, sem cadastro à parte).
export const listarBancosCartao = async (contaCartaoId: string): Promise<string[]> => {
  const res = await apiFetch<ApiResponse<string[]>>(`/api/faturas-cartao/${contaCartaoId}/bancos`)
  return res.dados ?? []
}

export const sugerirFaturaCartao = async (
  contaCartaoId: string, valor: number, data: string,
): Promise<FaturaCartao | null> => {
  const params = new URLSearchParams({ valor: String(valor), data })
  const res = await apiFetch<ApiResponse<unknown | null>>(`/api/faturas-cartao/${contaCartaoId}/sugestao?${params}`)
  return res.dados ? mapFatura(res.dados) : null
}

/**
 * Reclassifica uma saída já existente na conta corrente como pagamento de uma fatura de cartão —
 * o valor pago é sempre o do próprio lançamento, nunca informado à parte.
 */
export const vincularPagamentoFatura = async (dto: {
  contaOrigemId: string
  lancamentoId: string
  data: string
  contaCartaoId: string
  competencia: string
  faturaId?: string | null
}): Promise<PagamentoFatura> => {
  const res = await apiFetch<ApiResponse<unknown>>('/api/faturas-cartao/vincular-pagamento', {
    method: 'POST',
    body: JSON.stringify({
      ContaOrigemId: dto.contaOrigemId,
      LancamentoId: dto.lancamentoId,
      Data: dto.data,
      ContaCartaoId: dto.contaCartaoId,
      Competencia: dto.competencia,
      FaturaId: dto.faturaId ?? null,
    }),
  })
  return mapPagamento(res.dados)
}

/** Liga à fatura uma transferência que já chegou no cartão — nenhum lançamento novo. */
export const vincularPagamentoExistente = async (contaCartaoId: string, fatura: FaturaCartao, pagamento: PagamentoExistente): Promise<void> => {
  await apiFetch<ApiResponse<unknown>>(`/api/faturas-cartao/${contaCartaoId}/vincular-existente`, {
    method: 'POST',
    body: JSON.stringify({
      FaturaId: fatura.id, Competencia: fatura.competencia, LancamentoId: pagamento.lancamentoId, Data: pagamento.data,
    }),
  })
}

/** Pagamento sem origem: informa a conta de onde o dinheiro saiu. */
export const informarOrigemPagamento = async (pagamentoId: string, contaOrigemId: string): Promise<void> => {
  await apiFetch<ApiResponse<unknown>>(`/api/faturas-cartao/pagamentos/${pagamentoId}/origem`, {
    method: 'POST',
    body: JSON.stringify({ ContaOrigemId: contaOrigemId }),
  })
}

export const juntarFaturas = async (contaCartaoId: string, faturaMantidaId: string, faturaRemovidaId: string): Promise<void> => {
  await apiFetch<ApiResponse<null>>(`/api/faturas-cartao/${contaCartaoId}/juntar`, {
    method: 'POST',
    body: JSON.stringify({ FaturaMantidaId: faturaMantidaId, FaturaRemovidaId: faturaRemovidaId }),
  })
}

/** Define o banco de uma fatura (a virtual, sem banco, vira fatura real); junta com a do mesmo mês. */
export const definirBancoFatura = async (contaCartaoId: string, fatura: FaturaCartao, banco: string): Promise<void> => {
  await apiFetch<ApiResponse<null>>(`/api/faturas-cartao/${contaCartaoId}/definir-banco`, {
    method: 'POST',
    body: JSON.stringify({ FaturaId: fatura.id, Competencia: fatura.competencia, Banco: banco }),
  })
}

export const desvincularPagamentoFatura = async (id: string): Promise<void> => {
  await apiFetch<ApiResponse<null>>(`/api/faturas-cartao/${id}`, { method: 'DELETE' })
}

/**
 * Item F4: paga uma fatura direto da tela de Faturas, sem precisar de um lançamento já existente
 * (diferente de vincularPagamentoFatura) — cria a saída na conta de origem e a entrada no cartão
 * do zero. Se valor for omitido, paga o saldo devedor atual da fatura (pagamento integral).
 */
export const pagarFatura = async (contaCartaoId: string, dto: {
  contaOrigemId: string
  data: string
  competencia: string
  faturaId?: string | null
  valor?: number
}): Promise<PagamentoFatura> => {
  const res = await apiFetch<ApiResponse<unknown>>(`/api/faturas-cartao/${contaCartaoId}/pagar`, {
    method: 'POST',
    body: JSON.stringify({
      ContaOrigemId: dto.contaOrigemId, Data: dto.data, Competencia: dto.competencia,
      FaturaId: dto.faturaId ?? null, Valor: dto.valor,
    }),
  })
  return mapPagamento(res.dados)
}

/**
 * Item 9: lança uma compra parcelada direto no cartão — só a 1ª parcela (e as já vencidas) vira
 * lançamento, na fatura do banco; as futuras ficam previstas em Contas a Pagar até a fatura chegar.
 */
export const lancarCompraParcelada = async (contaCartaoId: string, dto: {
  descricao: string
  valorTotal: number
  categoria: string
  quantidadeParcelas: number
  data: string
  banco?: string
}): Promise<void> => {
  await apiFetch<ApiResponse<null>>(`/api/faturas-cartao/${contaCartaoId}/lancar-parcelado`, {
    method: 'POST',
    body: JSON.stringify({
      Descricao: dto.descricao,
      ValorTotal: dto.valorTotal,
      Categoria: dto.categoria,
      QuantidadeParcelas: dto.quantidadeParcelas,
      Data: dto.data,
      Banco: dto.banco || undefined,
    }),
  })
}

// Money Vision: "parcelamentos que já existem não aparecem" (item 5) — "Procurar parcelamentos".
export interface ParcelamentoEncontradoRetroativamente {
  parcelamentoId: string
  comerciante: string
  totalParcelas: number
  maiorParcelaJaReal: number
  parcelasRestantes: number
  valorRestante: number
  dataFinal: string | null
  status: string
}

export interface DeteccaoRetroativaParcelamentoResultado {
  parcelamentosEncontrados: number
  valorRestanteTotal: number
  dataFinal: string | null
  parcelamentos: ParcelamentoEncontradoRetroativamente[]
}

export const procurarParcelamentos = async (contaCartaoId: string): Promise<DeteccaoRetroativaParcelamentoResultado> => {
  const res = await apiFetch<ApiResponse<unknown>>(`/api/faturas-cartao/${contaCartaoId}/procurar-parcelamentos`, {
    method: 'POST',
  })
  const d = res.dados as Record<string, unknown>
  return {
    parcelamentosEncontrados: Number(d.parcelamentosEncontrados ?? 0),
    valorRestanteTotal: Number(d.valorRestanteTotal ?? 0),
    dataFinal: (d.dataFinal as string | null) ?? null,
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    parcelamentos: ((d.parcelamentos as any[]) ?? []).map(p => ({
      parcelamentoId: p.parcelamentoId, comerciante: p.comerciante ?? '', totalParcelas: p.totalParcelas ?? 0,
      maiorParcelaJaReal: p.maiorParcelaJaReal ?? 0, parcelasRestantes: p.parcelasRestantes ?? 0,
      valorRestante: p.valorRestante ?? 0, dataFinal: p.dataFinal ?? null, status: p.status ?? '',
    })),
  }
}
