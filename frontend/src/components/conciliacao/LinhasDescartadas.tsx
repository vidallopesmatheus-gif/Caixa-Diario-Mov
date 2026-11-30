import { fmtBRL, fmtDate } from '../../utils/format'
import type { LinhaDescartada } from '../../types'

const ROTULO: Record<string, string> = {
  Duplicata: 'já importada(s)',
  ForaDoPeriodo: 'fora do período escolhido',
  PeriodoConferido: 'no período conferido',
}

/** Money Vision: o que fica de fora da importação, com o motivo de cada linha. */
export default function LinhasDescartadas({ linhas, titulo }: { linhas: LinhaDescartada[]; titulo: string }) {
  if (linhas.length === 0) return null
  const resumo = Object.entries(ROTULO)
    .map(([motivo, rotulo]) => [linhas.filter(l => l.motivo === motivo).length, rotulo] as const)
    .filter(([qtd]) => qtd > 0)
    .map(([qtd, rotulo]) => `${qtd} ${rotulo}`)
    .join(' · ')
  return (
    <details className="conc-dica" style={{ margin: '8px 0' }}>
      <summary>{titulo}: {resumo}</summary>
      <ul style={{ margin: '6px 0 0 16px' }}>
        {linhas.map((l, i) => (
          <li key={i}>{fmtDate(l.data)} · {l.descricao} · {fmtBRL(l.valor)} — {l.detalhe}</li>
        ))}
      </ul>
    </details>
  )
}
