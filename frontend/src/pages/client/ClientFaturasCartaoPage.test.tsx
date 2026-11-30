import { render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import ClientFaturasCartaoPage from './ClientFaturasCartaoPage'
import * as AuthContextModule from '../../contexts/AuthContext'
import * as contasBancariasApi from '../../api/contasBancarias'
import * as faturasApi from '../../api/faturasCartao'
import type { ContaBancaria } from '../../types'
import type { FaturaCartao } from '../../api/faturasCartao'

vi.mock('../../contexts/AuthContext', async (importOriginal) => {
  const actual = await importOriginal<typeof AuthContextModule>()
  return { ...actual, useAuth: vi.fn() }
})
vi.mock('../../api/contasBancarias')
vi.mock('../../api/faturasCartao')

const mockUser = { usuarioId: 'cliente-1', nomeUsuario: 'cli1', perfil: 'cliente' as const, nomeCompleto: 'C', nomeEstabelecimento: '', token: 'tok' }

function conta(overrides: Partial<ContaBancaria>): ContaBancaria {
  return {
    id: 'cartoes', clienteId: 'cliente-1', nome: 'Cartões', tipo: 'CartaoCredito',
    saldoInicial: 0, saldoAtual: 0, entradasMes: 0, saidasMes: 0, pendentesCategorizacao: 0,
    ativa: true, dataCriacao: '2026-01-01', ...overrides,
  }
}

function fatura(overrides: Partial<FaturaCartao>): FaturaCartao {
  return {
    id: 'nubank-09', banco: 'Nubank', competencia: '2026-09', dataFechamento: '2026-09-21', dataVencimento: '2026-09-28',
    valorTotal: 2021.94, valorPago: 0, saldoDevedor: 2021.94, quantidadeCompras: 12, quantidadeEstornos: 0, valorEstornos: 0, status: 'Fechada',
    pagamentosExistentes: [], pagamentosSemOrigem: [], ...overrides,
  }
}

// fmtBRL separa "R$" do valor com espaço não separável.
const VINCULAR_0510 = /^Vincular o pagamento de 05\/10 \(R\$\s2\.021,94\)$/
const pagamento0510 = { lancamentoId: 'entrada-0510', data: '2026-10-05', valor: 2021.94, descricao: 'Pagamento de fatura' }

function renderPagina() {
  return render(
    <MemoryRouter initialEntries={['/banco/cartoes/faturas']}>
      <Routes>
        <Route path="/banco/:contaId/faturas" element={<ClientFaturasCartaoPage />} />
      </Routes>
    </MemoryRouter>,
  )
}

beforeEach(() => {
  vi.clearAllMocks()
  vi.mocked(AuthContextModule.useAuth).mockReturnValue({ user: mockUser, login: vi.fn(), logout: vi.fn() } as never)
  vi.mocked(contasBancariasApi.listarContasBancarias).mockResolvedValue([conta({}), conta({ id: 'nubank', nome: 'Nubank', tipo: 'ContaCorrente' })])
  vi.mocked(faturasApi.vincularPagamentoExistente).mockResolvedValue()
  vi.mocked(faturasApi.informarOrigemPagamento).mockResolvedValue()
  vi.mocked(faturasApi.juntarFaturas).mockResolvedValue()
  vi.mocked(faturasApi.desvincularPagamentoFatura).mockResolvedValue()
  vi.mocked(faturasApi.definirBancoFatura).mockResolvedValue()
  vi.mocked(faturasApi.listarBancosCartao).mockResolvedValue([])
})

describe('ClientFaturasCartaoPage', () => {
  it('should link the 05/10 transfer to the invoice when the user clicks the offer', async () => {
    const nubank = fatura({ pagamentosExistentes: [pagamento0510] })
    vi.mocked(faturasApi.listarFaturasCartao).mockResolvedValue([nubank])
    renderPagina()

    await userEvent.click(await screen.findByRole('button', { name: VINCULAR_0510 }))

    expect(faturasApi.vincularPagamentoExistente).toHaveBeenCalledWith('cartoes', nubank, pagamento0510)
  })

  it('should warn about a payment without origin and delete it when the user asks', async () => {
    vi.mocked(faturasApi.listarFaturasCartao).mockResolvedValue([
      fatura({ pagamentosSemOrigem: [{ pagamentoId: 'pag-1890', data: '2026-11-05', valor: 1890.70 }] }),
    ])
    renderPagina()

    expect(await screen.findByRole('alert')).toHaveTextContent(/Pagamento de R\$\s1\.890,70 em 05\/11\/2026 entrou no cartão sem sair de conta nenhuma/)
    await userEvent.click(screen.getByRole('button', { name: 'Excluir' }))

    expect(faturasApi.desvincularPagamentoFatura).toHaveBeenCalledWith('pag-1890')
  })

  it('should record the origin account when the user says where the payment came from', async () => {
    vi.mocked(faturasApi.listarFaturasCartao).mockResolvedValue([
      fatura({ pagamentosSemOrigem: [{ pagamentoId: 'pag-1890', data: '2026-11-05', valor: 1890.70 }] }),
    ])
    renderPagina()

    await userEvent.click(await screen.findByRole('button', { name: 'De onde saiu?' }))
    await userEvent.selectOptions(screen.getByLabelText('Conta de origem'), 'nubank')
    await userEvent.click(screen.getByRole('button', { name: 'Confirmar' }))

    expect(faturasApi.informarOrigemPagamento).toHaveBeenCalledWith('pag-1890', 'nubank')
  })

  it('should merge two invoices of the same bank and month when the user clicks "Juntar as duas"', async () => {
    vi.mocked(faturasApi.listarFaturasCartao).mockResolvedValue([
      fatura({ id: 'c6-a', banco: 'C6', competencia: '2026-10', dataVencimento: '2026-10-15', valorTotal: 349.17, saldoDevedor: 349.17 }),
      fatura({ id: 'c6-b', banco: 'C6', competencia: '2026-10', dataVencimento: '2026-10-15', valorTotal: 119.58, saldoDevedor: 119.58 }),
    ])
    renderPagina()

    const botoes = await screen.findAllByRole('button', { name: 'Juntar as duas' })
    await userEvent.click(botoes[0])

    expect(botoes).toHaveLength(1)
    expect(faturasApi.juntarFaturas).toHaveBeenCalledWith('cartoes', 'c6-a', 'c6-b')
  })

  it('should show the refund count next to the purchases when the invoice has a refund', async () => {
    vi.mocked(faturasApi.listarFaturasCartao).mockResolvedValue([
      fatura({ id: 'nubank-11', competencia: '2026-11', quantidadeCompras: 28, quantidadeEstornos: 1, valorEstornos: 19.95, valorTotal: 1890.70 }),
    ])
    renderPagina()

    expect(await screen.findByText(/28 compra\(s\) · 1 estorno\(s\)/)).toBeInTheDocument()
  })

  it('should set the bank of an invoice without bank when the user confirms', async () => {
    vi.mocked(faturasApi.listarBancosCartao).mockResolvedValue(['Nubank', 'C6'])
    const semBanco = fatura({ id: 'sem-banco', banco: 'Não informado' })
    vi.mocked(faturasApi.listarFaturasCartao).mockResolvedValue([semBanco])
    renderPagina()

    await userEvent.click(await screen.findByRole('button', { name: 'Definir banco' }))
    await userEvent.type(screen.getByLabelText('Banco'), 'Nubank')
    await userEvent.click(screen.getByRole('button', { name: 'Confirmar' }))

    expect(faturasApi.definirBancoFatura).toHaveBeenCalledWith('cartoes', semBanco, 'Nubank')
  })

  it('should offer the existing transfer inside the pay modal before creating a new payment', async () => {
    vi.mocked(faturasApi.listarFaturasCartao).mockResolvedValue([fatura({ pagamentosExistentes: [pagamento0510] })])
    renderPagina()

    await userEvent.click(await screen.findByRole('button', { name: 'Pagar' }))

    expect(screen.getByText(/Já existe uma transferência para o cartão neste ciclo/)).toBeInTheDocument()
    // Um na lista, outro dentro do modal.
    expect(screen.getAllByRole('button', { name: VINCULAR_0510 })).toHaveLength(2)
  })
})
