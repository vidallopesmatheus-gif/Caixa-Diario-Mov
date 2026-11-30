import { useState, useEffect, useCallback } from 'react'
import { useNavigate, useParams } from 'react-router-dom'
import { useAuth } from '../../contexts/AuthContext'
import { listarContasBancarias } from '../../api/contasBancarias'
import {
  definirBancoFatura, desvincularPagamentoFatura, informarOrigemPagamento, juntarFaturas, listarBancosCartao,
  listarFaturasCartao, pagarFatura, vincularPagamentoExistente,
} from '../../api/faturasCartao'
import type { FaturaCartao, PagamentoExistente, PagamentoSemOrigem } from '../../api/faturasCartao'
import { fmtBRL, todayISO } from '../../utils/format'
import Modal from '../../components/shared/Modal'
import type { ContaBancaria } from '../../types'
import './ClientContasBancarias.css'
import './ClientContaDetalhe.css'

function fmtNum(n: number) {
  if (!n) return ''
  return n.toLocaleString('pt-BR', { minimumFractionDigits: 2, maximumFractionDigits: 2 })
}
function parseBRL(s: string): number {
  return parseFloat(s.replace(/\./g, '').replace(',', '.')) || 0
}

interface Props { clienteIdOverride?: string }

const STATUS_COR: Record<FaturaCartao['status'], string> = {
  Aberta: 'var(--tx3)',
  Fechada: 'var(--warning)',
  Parcial: 'var(--warning)',
  Paga: 'var(--success)',
}

function fmtDate(iso: string): string {
  return iso.slice(0, 10).split('-').reverse().join('/')
}

function fmtCompetencia(competencia: string): string {
  const [ano, mes] = competencia.split('-')
  const nomes = ['jan', 'fev', 'mar', 'abr', 'mai', 'jun', 'jul', 'ago', 'set', 'out', 'nov', 'dez']
  return `${nomes[Number(mes) - 1]}/${ano}`
}

// "Sem banco informado" (fatura virtual) ou o texto "Não informado" que já foi gravado como banco.
function semBanco(f: FaturaCartao): boolean {
  return !f.banco || /^n[aã]o informado$/i.test(f.banco.trim())
}

function rotuloVincular(p: PagamentoExistente): string {
  return `Vincular o pagamento de ${fmtDate(p.data).slice(0, 5)} (${fmtBRL(p.valor)})`
}

// Money Vision ("C6 10/2026 dividida em duas"): outra fatura do mesmo banco com a mesma competência
// ou o mesmo mês de vencimento é, quase sempre, a mesma fatura do banco partida.
function mesmaFaturaDoBanco(f: FaturaCartao, faturasDoBanco: FaturaCartao[]): FaturaCartao | undefined {
  if (!f.id) return undefined
  return faturasDoBanco.find(o => o.id && o.id !== f.id
    && (o.competencia === f.competencia || o.dataVencimento.slice(0, 7) === f.dataVencimento.slice(0, 7)))
}

/** Item 9: tela dedicada listando as faturas de um cartão (aberta/fechada/paga), ciclo a ciclo —
 * reaproveita a mesma API já usada no modal "Pagamento de fatura" do Caixa. */
export default function ClientFaturasCartaoPage({ clienteIdOverride }: Props) {
  const { contaId } = useParams<{ contaId: string }>()
  const { user } = useAuth()
  const navigate = useNavigate()
  const clienteId = clienteIdOverride ?? user?.usuarioId ?? null

  const [conta, setConta] = useState<ContaBancaria | null>(null)
  const [contasOrigem, setContasOrigem] = useState<ContaBancaria[]>([])
  const [faturas, setFaturas] = useState<FaturaCartao[]>([])
  const [loading, setLoading] = useState(true)
  const [msg, setMsg] = useState('')
  const [pagarAlvo, setPagarAlvo] = useState<FaturaCartao | null>(null)
  const [origemAlvo, setOrigemAlvo] = useState<PagamentoSemOrigem | null>(null)
  const [bancoAlvo, setBancoAlvo] = useState<FaturaCartao | null>(null)
  const [executando, setExecutando] = useState(false)

  const carregar = useCallback(async () => {
    if (!clienteId || !contaId) return
    setLoading(true)
    setMsg('')
    try {
      const [contas, lista] = await Promise.all([
        listarContasBancarias(clienteId),
        listarFaturasCartao(contaId),
      ])
      setConta(contas.find(c => c.id === contaId) ?? null)
      setContasOrigem(contas.filter(c => c.ativa && c.tipo !== 'CartaoCredito'))
      setFaturas(lista)
    } catch (e: unknown) {
      setMsg(e instanceof Error ? e.message : 'Erro ao carregar faturas.')
    } finally {
      setLoading(false)
    }
  }, [clienteId, contaId])

  useEffect(() => { carregar() }, [carregar])

  async function executar(acao: () => Promise<void>, sucesso: string) {
    setExecutando(true)
    setMsg('')
    try {
      await acao()
      await carregar()
      setMsg(sucesso)
    } catch (e: unknown) {
      setMsg(e instanceof Error ? e.message : 'Erro ao atualizar a fatura.')
    } finally {
      setExecutando(false)
    }
  }

  if (loading) return <p style={{ color: 'var(--tx3)' }}>Carregando...</p>

  // Item 8: agrupa por banco/emissor — a conta "Cartões" é única pra todos os cartões, então sem
  // isso as faturas de bancos diferentes ficariam misturadas numa lista só.
  const porBanco = new Map<string, FaturaCartao[]>()
  for (const f of faturas) {
    const chave = f.banco ?? 'Sem banco informado'
    const grupo = porBanco.get(chave) ?? []
    grupo.push(f)
    porBanco.set(chave, grupo)
  }

  return (
    <>
      <div className="cd-header">
        <div>
          <button className="cd-btn-voltar" onClick={() => navigate(`/banco/${contaId}`)}>← Voltar</button>
          <h2 className="cd-titulo">💳 Faturas · {conta?.nome ?? ''}</h2>
          <div className="cd-subtitulo">Uma linha por ciclo de fechamento, mais recente primeiro</div>
        </div>
      </div>

      {msg && <div className="cd-msg cd-msg-aviso">{msg}</div>}

      {faturas.length === 0 ? (
        <p style={{ color: 'var(--tx3)', fontSize: 13 }}>Nenhuma fatura encontrada nesta conta ainda.</p>
      ) : (
        Array.from(porBanco.entries()).map(([banco, faturasDoBanco]) => (
          <div key={banco} style={{ marginBottom: 16 }}>
            <div style={{ fontSize: 13, fontWeight: 700, color: 'var(--tx2)', margin: '12px 0 6px' }}>{banco}</div>
            <div className="contas-section">
              {faturasDoBanco.map(f => (
                <div key={f.id ?? f.competencia} className="cb-conta-item">
                  <div className="cb-conta-info">
                    <div className="cb-conta-nome">
                      {fmtCompetencia(f.competencia)}
                      <span style={{
                        marginLeft: 8, fontSize: 11, fontWeight: 700, textTransform: 'uppercase',
                        color: STATUS_COR[f.status], border: `1px solid ${STATUS_COR[f.status]}`,
                        borderRadius: 999, padding: '1px 8px',
                      }}>
                        {f.status}
                      </span>
                    </div>
                    <div className="cb-conta-meta">
                      Fecha {fmtDate(f.dataFechamento)} · Vence {fmtDate(f.dataVencimento)} · {f.quantidadeCompras} compra(s)
                      {f.quantidadeEstornos > 0 && <> · {f.quantidadeEstornos} estorno(s) (−{fmtBRL(f.valorEstornos)})</>}
                    </div>
                    <div className="cb-conta-resumo-mes">
                      Total: {fmtBRL(f.valorTotal)}
                      {f.valorPago > 0 && <> · Pago: <span className="val-green">{fmtBRL(f.valorPago)}</span></>}
                    </div>
                  </div>
                  <div className={`cb-conta-saldo ${f.saldoDevedor > 0 ? 'val-red' : 'val-green'}`}>
                    {fmtBRL(f.saldoDevedor)}
                  </div>
                  {(f.status !== 'Paga' || semBanco(f)) && (
                    <div className="cb-conta-acoes">
                      {semBanco(f) && <button className="cb-btn-editar" onClick={() => setBancoAlvo(f)}>Definir banco</button>}
                      {f.status !== 'Paga' && <button className="cb-btn-editar" onClick={() => setPagarAlvo(f)}>Pagar</button>}
                    </div>
                  )}
                  {f.pagamentosSemOrigem.map(p => (
                    <div key={p.pagamentoId} className="cd-msg cd-msg-aviso" role="alert" style={{ width: '100%' }}>
                      ⚠️ Pagamento de {fmtBRL(p.valor)} em {fmtDate(p.data)} entrou no cartão sem sair de conta nenhuma — não abate a fatura.{' '}
                      <button className="cb-btn-editar" disabled={executando} onClick={() => setOrigemAlvo(p)}>De onde saiu?</button>{' '}
                      <button className="cb-btn-editar" disabled={executando}
                        onClick={() => executar(() => desvincularPagamentoFatura(p.pagamentoId), 'Pagamento sem origem excluído.')}>
                        Excluir
                      </button>
                    </div>
                  ))}
                  {f.status !== 'Paga' && f.pagamentosExistentes.map(p => (
                    <div key={p.lancamentoId} className="cb-conta-acoes" style={{ width: '100%' }}>
                      <button className="cb-btn-editar" disabled={executando}
                        onClick={() => executar(() => vincularPagamentoExistente(contaId!, f, p), 'Pagamento vinculado à fatura.')}>
                        {rotuloVincular(p)}
                      </button>
                    </div>
                  ))}
                  {(() => {
                    const outra = mesmaFaturaDoBanco(f, faturasDoBanco)
                    // Só uma das duas mostra o botão (a primeira da lista fica, a outra entra nela).
                    if (!outra || faturasDoBanco.indexOf(outra) < faturasDoBanco.indexOf(f)) return null
                    return (
                      <div className="cb-conta-acoes" style={{ width: '100%' }}>
                        <span style={{ fontSize: 12, color: 'var(--tx3)' }}>Parece a mesma fatura de {fmtCompetencia(outra.competencia)} ({fmtBRL(outra.valorTotal)}).</span>{' '}
                        <button className="cb-btn-editar" disabled={executando}
                          onClick={() => executar(() => juntarFaturas(contaId!, f.id!, outra.id!), 'Faturas juntadas.')}>
                          Juntar as duas
                        </button>
                      </div>
                    )
                  })()}
                </div>
              ))}
            </div>
          </div>
        ))
      )}

      {pagarAlvo && contaId && (
        <PagarFaturaModal
          contaCartaoId={contaId}
          fatura={pagarAlvo}
          contasOrigem={contasOrigem}
          onClose={() => setPagarAlvo(null)}
          onPago={async () => { setPagarAlvo(null); await carregar() }}
        />
      )}

      {bancoAlvo && contaId && (
        <DefinirBancoModal
          contaCartaoId={contaId}
          fatura={bancoAlvo}
          onClose={() => setBancoAlvo(null)}
          onConfirmar={banco => {
            const alvo = bancoAlvo
            setBancoAlvo(null)
            executar(() => definirBancoFatura(contaId, alvo, banco), `Banco da fatura definido: ${banco}.`)
          }}
        />
      )}

      {origemAlvo && (
        <OrigemPagamentoModal
          pagamento={origemAlvo}
          contasOrigem={contasOrigem}
          onClose={() => setOrigemAlvo(null)}
          onConfirmar={contaOrigemId => {
            const alvo = origemAlvo
            setOrigemAlvo(null)
            executar(() => informarOrigemPagamento(alvo.pagamentoId, contaOrigemId), 'Conta de origem informada.')
          }}
        />
      )}
    </>
  )
}

function PagarFaturaModal({ contaCartaoId, fatura, contasOrigem, onClose, onPago }: {
  contaCartaoId: string
  fatura: FaturaCartao
  contasOrigem: ContaBancaria[]
  onClose: () => void
  onPago: () => void
}) {
  const [contaOrigemId, setContaOrigemId] = useState(contasOrigem[0]?.id ?? '')
  const [data, setData] = useState(todayISO())
  const [valorDisplay, setValorDisplay] = useState(fmtNum(fatura.saldoDevedor))
  const [erro, setErro] = useState('')
  const [salvando, setSalvando] = useState(false)

  const handleVincular = async (p: PagamentoExistente) => {
    setErro('')
    setSalvando(true)
    try {
      await vincularPagamentoExistente(contaCartaoId, fatura, p)
      onPago()
    } catch (e: unknown) {
      setErro(e instanceof Error ? e.message : 'Erro ao vincular o pagamento.')
    } finally {
      setSalvando(false)
    }
  }

  const handlePagar = async () => {
    setErro('')
    const valor = parseBRL(valorDisplay)
    if (!contaOrigemId) { setErro('Selecione a conta de origem.'); return }
    if (valor <= 0) { setErro('Informe um valor maior que zero.'); return }
    setSalvando(true)
    try {
      await pagarFatura(contaCartaoId, { contaOrigemId, data, competencia: fatura.competencia, faturaId: fatura.id, valor })
      onPago()
    } catch (e: unknown) {
      setErro(e instanceof Error ? e.message : 'Erro ao pagar fatura.')
    } finally {
      setSalvando(false)
    }
  }

  return (
    <Modal open title={`Pagar fatura ${fmtCompetencia(fatura.competencia)}`} onClose={onClose} footer={
      <>
        <button className="btn-cancel" onClick={onClose}>Cancelar</button>
        <button className="btn-primary" onClick={handlePagar} disabled={salvando}>
          {salvando ? 'Pagando...' : 'Confirmar pagamento'}
        </button>
      </>
    }>
      {erro && <div className="cd-msg cd-msg-aviso">{erro}</div>}
      {fatura.pagamentosExistentes.length > 0 && (
        <div className="cd-msg" style={{ marginBottom: 12 }}>
          Já existe uma transferência para o cartão neste ciclo — se foi ela que pagou, vincule em vez de pagar de novo:
          {fatura.pagamentosExistentes.map(p => (
            <div key={p.lancamentoId} style={{ marginTop: 6 }}>
              <button className="cb-btn-editar" onClick={() => handleVincular(p)} disabled={salvando}>{rotuloVincular(p)}</button>
            </div>
          ))}
        </div>
      )}
      <div className="inp-group">
        <label htmlFor="pagar-conta-origem">Conta de origem</label>
        <select id="pagar-conta-origem" value={contaOrigemId} onChange={e => setContaOrigemId(e.target.value)}>
          <option value="">Selecione...</option>
          {contasOrigem.map(c => <option key={c.id} value={c.id}>{c.nome}</option>)}
        </select>
      </div>
      <div className="inp-group">
        <label>Data</label>
        <input type="date" value={data} onChange={e => setData(e.target.value)} />
      </div>
      <div className="inp-group">
        <label>Valor (saldo devedor: {fmtBRL(fatura.saldoDevedor)})</label>
        <div className="val-input-wrap">
          <span className="val-prefix">R$</span>
          <input
            type="text" inputMode="decimal" value={valorDisplay}
            onChange={e => setValorDisplay(e.target.value)}
            onBlur={() => setValorDisplay(fmtNum(parseBRL(valorDisplay)))}
          />
        </div>
      </div>
    </Modal>
  )
}

function OrigemPagamentoModal({ pagamento, contasOrigem, onClose, onConfirmar }: {
  pagamento: PagamentoSemOrigem
  contasOrigem: ContaBancaria[]
  onClose: () => void
  onConfirmar: (contaOrigemId: string) => void
}) {
  const [contaOrigemId, setContaOrigemId] = useState('')
  return (
    <Modal open title={`De onde saiu o pagamento de ${fmtBRL(pagamento.valor)}?`} onClose={onClose} footer={
      <>
        <button className="btn-cancel" onClick={onClose}>Cancelar</button>
        <button className="btn-primary" disabled={!contaOrigemId} onClick={() => onConfirmar(contaOrigemId)}>Confirmar</button>
      </>
    }>
      <p style={{ fontSize: 13, color: 'var(--tx2)', marginBottom: 12 }}>
        Em {fmtDate(pagamento.data)}. Se a saída já está no extrato da conta, ela é reaproveitada; senão, é lançada.
      </p>
      <div className="inp-group">
        <label htmlFor="origem-conta">Conta de origem</label>
        <select id="origem-conta" value={contaOrigemId} onChange={e => setContaOrigemId(e.target.value)}>
          <option value="">Selecione...</option>
          {contasOrigem.map(c => <option key={c.id} value={c.id}>{c.nome}</option>)}
        </select>
      </div>
    </Modal>
  )
}

function DefinirBancoModal({ contaCartaoId, fatura, onClose, onConfirmar }: {
  contaCartaoId: string
  fatura: FaturaCartao
  onClose: () => void
  onConfirmar: (banco: string) => void
}) {
  const [banco, setBanco] = useState('')
  const [bancos, setBancos] = useState<string[]>([])
  useEffect(() => { listarBancosCartao(contaCartaoId).then(setBancos).catch(() => setBancos([])) }, [contaCartaoId])
  return (
    <Modal open title={`Banco da fatura de ${fmtCompetencia(fatura.competencia)}`} onClose={onClose} footer={
      <>
        <button className="btn-cancel" onClick={onClose}>Cancelar</button>
        <button className="btn-primary" disabled={!banco.trim()} onClick={() => onConfirmar(banco.trim())}>Confirmar</button>
      </>
    }>
      <p style={{ fontSize: 13, color: 'var(--tx2)', marginBottom: 12 }}>
        Se esse banco já tem a fatura deste mês, as duas viram uma só.
      </p>
      <div className="inp-group">
        <label htmlFor="definir-banco">Banco</label>
        <input id="definir-banco" list="definir-banco-opcoes" value={banco} onChange={e => setBanco(e.target.value)} />
        <datalist id="definir-banco-opcoes">
          {bancos.filter(b => !/^n[aã]o informado$/i.test(b)).map(b => <option key={b} value={b} />)}
        </datalist>
      </div>
    </Modal>
  )
}
