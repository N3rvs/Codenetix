import { useState } from 'react'
import type { InstanceHealthReason } from '../api/generated'
import { BrandMark } from './BrandMark'
import { Icon } from './StatusBadge'

export interface DiagnosticScreenProps {
  reasons: readonly string[]
  details?: readonly InstanceHealthReason[]
  onOpenSettings?: () => void
  onOpenWizard?: () => void
  onRetry?: () => void
}

export function DiagnosticScreen({
  reasons,
  details = [],
  onOpenSettings,
  onOpenWizard,
  onRetry,
}: DiagnosticScreenProps) {
  const [copied, setCopied] = useState(false)

  const items: readonly InstanceHealthReason[] =
    details.length > 0
      ? details
      : reasons.map((r, i) => ({
          code: `reason_${i}`,
          title: 'Hay un ajuste pendiente',
          action: 'Revisa los detalles técnicos para completarlo.',
          actionKind: 'docs',
          technicalDetail: r,
        }))

  const technicalText = items.map((item) => item.technicalDetail).join('\n')

  const handleCopy = async () => {
    try {
      await navigator.clipboard.writeText(technicalText)
      setCopied(true)
    } catch {
      setCopied(false)
    }
  }

  return (
    <main className="status-screen">
      <section className="status-card status-card-wide wizard-card" aria-labelledby="diagnostic-title">
        <div className="wizard-top">
          <div className="status-brand">
            <BrandMark size={32} />
            <span>CodeNetix</span>
          </div>
          {onRetry ? (
            <button type="button" className="btn btn-ghost btn-sm" onClick={onRetry}>
              <Icon name="refresh" />
              Comprobar ahora
            </button>
          ) : null}
        </div>

        <h1 id="diagnostic-title">Falta completar un paso</h1>
        <p className="wizard-lead">En cuanto esté resuelto, CodeNetix arranca solo sin reiniciar.</p>

        <ul className="diagnostic-checklist">
          {items.map((item) => (
            <li key={`${item.code}:${item.title}`} className="diagnostic-item">
              <div>
                <strong>{item.title}</strong>
                <p className="diagnostic-action">{item.action}</p>
              </div>
              {item.actionKind === 'open_settings' || item.actionKind === 'connect_github' ? (
                onOpenWizard ? (
                  <button type="button" className="btn btn-primary btn-sm" onClick={onOpenWizard}>
                    Abrir asistente
                  </button>
                ) : onOpenSettings ? (
                  <button type="button" className="btn btn-primary btn-sm" onClick={onOpenSettings}>
                    Configurar
                  </button>
                ) : null
              ) : item.actionKind === 'open_docker' ? (
                <a
                  href="https://docs.docker.com/get-docker/"
                  target="_blank"
                  rel="noopener noreferrer"
                  className="btn btn-sm"
                >
                  Docker Desktop
                  <Icon name="arrowUpRight" />
                </a>
              ) : null}
            </li>
          ))}
        </ul>

        {technicalText ? (
          <details className="fold">
            <summary>Detalles técnicos</summary>
            <div className="callback-url-row">
              <pre className="diagnostic-tech-pre">{technicalText}</pre>
              <button type="button" className="btn btn-sm" onClick={() => void handleCopy()}>
                {copied ? 'Copiado' : 'Copiar'}
              </button>
            </div>
          </details>
        ) : null}
      </section>
    </main>
  )
}
