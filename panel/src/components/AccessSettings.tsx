import { useEffect, useState } from 'react'
import { fetchAccessPolicy, UnauthorizedError, updateAccessPolicy } from '../api/client'
import type { AccessPolicyResponse } from '../api/generated'
import { TextInput, validateGitHubOrganization } from './FormFields'
import { Icon, Loading } from './StatusBadge'

export function parseAllowedUsersInput(raw: string): string[] {
  return raw
    .split(/[,\s]+/)
    .map((item) => item.trim().replace(/^@/, ''))
    .filter(Boolean)
}

export interface AccessSettingsProps {
  token: string
  onLogout: (reason?: string) => void
  initialPolicy?: AccessPolicyResponse | null
}

export function AccessSettings({ token, onLogout, initialPolicy = null }: AccessSettingsProps) {
  const [policy, setPolicy] = useState<AccessPolicyResponse | null>(initialPolicy)
  const [usersInput, setUsersInput] = useState(() => (initialPolicy?.allowedUsers ?? []).join(', '))
  const [orgInput, setOrgInput] = useState(() => initialPolicy?.allowedOrganization ?? '')
  const [orgError, setOrgError] = useState<string | null>(null)
  const [ownerInput, setOwnerInput] = useState(() => initialPolicy?.ownerLogin ?? '')
  const [loadError, setLoadError] = useState<string | null>(null)
  const [saving, setSaving] = useState(false)
  const [saveError, setSaveError] = useState<string | null>(null)
  const [savedNotice, setSavedNotice] = useState<string | null>(null)

  useEffect(() => {
    if (initialPolicy) {
      return
    }
    const controller = new AbortController()
    fetchAccessPolicy(token, controller.signal)
      .then((loaded) => {
        if (controller.signal.aborted) return
        setPolicy(loaded)
        setUsersInput(loaded.allowedUsers.join(', '))
        setOrgInput(loaded.allowedOrganization ?? '')
        setOwnerInput(loaded.ownerLogin ?? '')
        setLoadError(null)
      })
      .catch((err: unknown) => {
        if (controller.signal.aborted) return
        if (err instanceof UnauthorizedError) {
          onLogout(err.message)
          return
        }
        setLoadError(err instanceof Error ? err.message : 'No se ha podido cargar la lista de acceso.')
      })
    return () => controller.abort()
  }, [token, initialPolicy, onLogout])

  const handleSubmit = async (event: React.FormEvent) => {
    event.preventDefault()
    if (saving || !policy?.canEdit) {
      return
    }
    const validationError = validateGitHubOrganization(orgInput)
    if (validationError) {
      setOrgError(validationError)
      return
    }

    setSaving(true)
    setSaveError(null)
    setSavedNotice(null)
    try {
      const updated = await updateAccessPolicy(token, {
        allowedUsers: parseAllowedUsersInput(usersInput),
        allowedOrganization: orgInput.trim() || null,
        ownerLogin: policy.canEditOwner ? ownerInput.trim().replace(/^@/, '') || null : null,
      })
      setPolicy(updated)
      setUsersInput(updated.allowedUsers.join(', '))
      setOrgInput(updated.allowedOrganization ?? '')
      setOwnerInput(updated.ownerLogin ?? '')
      setSavedNotice('Lista de acceso guardada.')
    } catch (err) {
      if (err instanceof UnauthorizedError) {
        onLogout(err.message)
        return
      }
      setSaveError(err instanceof Error ? err.message : 'No se pudo guardar la lista de acceso.')
    } finally {
      setSaving(false)
    }
  }

  return (
    <section className="github-connection" aria-labelledby="access-settings-title">
      <div className="secret-field-head">
        <h3 id="access-settings-title">Quién puede entrar</h3>
        {policy?.ownerLogin ? <span className="pill">Propietaria: @{policy.ownerLogin}</span> : null}
      </div>

      {policy === null && !loadError ? <Loading label="Comprobando permisos de acceso…" inline /> : null}
      {loadError ? (
        <div className="error-banner" role="alert">
          {loadError}
        </div>
      ) : null}

      {policy && policy.canEdit ? (
        <form className="github-connect" onSubmit={(e) => void handleSubmit(e)} noValidate>
          <p className="secret-help">
            Solo la propietaria puede añadir o quitar personas. Las cuentas indicadas aquí podrán entrar con su botón de
            GitHub.
          </p>
          {!policy.ownerLogin ? (
            <div className="warning-banner" role="status">
              No hay propietaria: nadie puede gestionar el acceso con GitHub. Entra con el token de administrador e
              indica aquí el usuario de GitHub de la propietaria.
            </div>
          ) : null}
          {policy.canEditOwner ? (
            <TextInput
              id="access-owner"
              label="Propietaria (usuario de GitHub)"
              placeholder="tu-usuario"
              autoComplete="off"
              spellCheck={false}
              value={ownerInput}
              onValueChange={setOwnerInput}
              disabled={saving}
            />
          ) : null}
          <TextInput
            id="access-allowed-users"
            label="Usuarios de GitHub permitidos (separados por comas)"
            placeholder="alice, bob"
            value={usersInput}
            onValueChange={setUsersInput}
            disabled={saving}
          />
          <TextInput
            id="access-allowed-org"
            label="Miembros de la organización (opcional)"
            placeholder="mi-organizacion"
            value={orgInput}
            error={orgError}
            onValueChange={(value) => {
              setOrgInput(value)
              if (orgError) {
                setOrgError(validateGitHubOrganization(value))
              }
            }}
            onBlur={() => setOrgError(validateGitHubOrganization(orgInput))}
            disabled={saving}
          />
          <p className="secret-help">
            Requiere que la GitHub App tenga el permiso Members (lectura) e instalada en esa organización.
          </p>
          {saveError ? (
            <div className="error-banner" role="alert">
              {saveError}
            </div>
          ) : null}
          {savedNotice ? (
            <div className="success-banner" role="status">
              {savedNotice}
            </div>
          ) : null}
          <div className="modal-actions">
            <button type="submit" className="btn btn-primary btn-sm" disabled={saving} aria-busy={saving || undefined}>
              {saving ? <Icon name="spinner" /> : null}
              {saving ? 'Guardando…' : 'Guardar acceso'}
            </button>
          </div>
        </form>
      ) : policy ? (
        <div className="secret-status">
          <p>
            Solo <strong>{policy.ownerLogin ? `@${policy.ownerLogin}` : 'la propietaria'}</strong> puede añadir o
            quitar personas.
          </p>
          {policy.allowedUsers.length > 0 ? <p>Usuarios: {policy.allowedUsers.join(', ')}</p> : null}
          {policy.allowedOrganization ? <p>Organización: {policy.allowedOrganization}</p> : null}
        </div>
      ) : null}
    </section>
  )
}
