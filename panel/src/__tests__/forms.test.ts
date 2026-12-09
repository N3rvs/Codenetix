import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { describe, expect, it } from 'vitest'
import {
  SecretInput,
  TextInput,
  validateAdminToken,
  validateGitHubOrganization,
  validateIssueUrl,
  validateSecretDraft,
} from '../components/FormFields'
import { GitHubConnection } from '../components/GitHubConnection'
import { LaunchWorkModal } from '../components/LaunchWorkModal'
import { SecretsSettings } from '../components/SecretsSettings'

describe('validación de formularios (10.5)', () => {
  it('valida URLs de issues de GitHub recortando espacios', () => {
    expect(validateIssueUrl('   ')).toBe('Escribe la URL de una issue de GitHub.')
    expect(validateIssueUrl('no-es-url')).toBe('Usa el formato https://github.com/owner/repo/issues/123.')
    expect(validateIssueUrl('https://github.com/acme/web/pull/10')).toBe(
      'Usa el formato https://github.com/owner/repo/issues/123.',
    )
    expect(validateIssueUrl('  https://github.com/acme/web/issues/42  ')).toBeNull()
  })

  it('valida organizaciones de GitHub opcionales', () => {
    expect(validateGitHubOrganization('')).toBeNull()
    expect(validateGitHubOrganization('  acme-corp  ')).toBeNull()
    expect(validateGitHubOrganization('acme/web')).toContain('letras, números y guiones')
    expect(validateGitHubOrganization('-acme')).toContain('letras, números y guiones')
  })

  it('valida el token de administrador y borradores de secretos', () => {
    expect(validateAdminToken('  ')).toBe('Introduce el admin-token para acceder al Panel.')
    expect(validateAdminToken('cnx_123 456')).toBe('El token no puede contener espacios.')
    expect(validateAdminToken('  cnx_abc123  ')).toBeNull()

    expect(validateSecretDraft('')).toBeNull()
    expect(validateSecretDraft('sk-ant-123 456')).toBe('La clave no puede contener espacios ni saltos de línea.')
    expect(validateSecretDraft('  sk-ant-123  ')).toBeNull()
  })
})

describe('componentes de campo reutilizables (10.5)', () => {
  it('TextInput asocia label, marca obligatorio y enlaza error y ayuda por aria-describedby', () => {
    const html = renderToStaticMarkup(
      createElement(TextInput, {
        id: 'issue-url',
        label: 'URL de la issue',
        required: true,
        hint: 'Ejemplo: https://github.com/acme/web/issues/1',
        error: 'Formato incorrecto',
        value: 'bad',
        onChange: () => {},
      }),
    )
    expect(html).toContain('<label for="issue-url"')
    expect(html).toContain('(obligatorio)')
    expect(html).toContain('aria-required="true"')
    expect(html).toContain('aria-invalid="true"')
    expect(html).toContain('aria-describedby="issue-url-error issue-url-hint"')
    expect(html).toContain('id="issue-url-error"')
    expect(html).toContain('role="alert"')
    expect(html).toContain('Formato incorrecto')
  })

  it('SecretInput incluye botón mostrar/ocultar con aria-pressed', () => {
    const html = renderToStaticMarkup(
      createElement(SecretInput, {
        id: 'api-key',
        label: 'Key de Anthropic',
        value: '',
        onChange: () => {},
      }),
    )
    expect(html).toContain('type="password"')
    expect(html).toContain('aria-label="Mostrar Key de Anthropic"')
    expect(html).toContain('aria-pressed="false"')
  })

  it('SecretsSettings nunca rellena el valor guardado y usa SecretInput con mostrar/ocultar', () => {
    const html = renderToStaticMarkup(
      createElement(SecretsSettings, {
        token: 'tok',
        mode: 'setup',
        initialSettings: {
          status: 'Diagnostic',
          keysMissing: true,
          reasons: [],
          notice: null,
          checks: [],
          secrets: [
            {
              id: 'AnthropicApiKey',
              configured: true,
              editable: true,
              source: 'Panel',
              hint: '9xyz',
              environmentVariable: 'CODENETIX__Providers__Anthropic__ApiKey',
              detectedVariable: null,
            },
          ],
        },
        onSaved: () => {},
        onLogout: () => {},
      }),
    )
    expect(html).toContain('id="secret-AnthropicApiKey"')
    expect(html).toContain('aria-label="Mostrar Key de Anthropic"')
    expect(html).toContain('value=""')
    expect(html).toContain('termina en 9xyz')
  })

  it('GitHubConnection envuelve el campo de organización en un form para enviar con Enter', () => {
    const html = renderToStaticMarkup(
      createElement(GitHubConnection, {
        token: 'tok',
        initialConnection: {
          mode: 'None',
          tokenSource: 'None',
          tokenVariable: null,
          panelTokenIgnored: false,
          app: null,
          installations: [],
          installationsError: null,
        },
        onLogout: () => {},
      }),
    )
    expect(html).toContain('<form class="github-connect"')
    expect(html).toContain('id="github-organization"')
    expect(html).toContain('type="submit"')
  })

  it('LaunchWorkModal en pestaña Pegar enlace marca el campo obligatorio y no permite envío vacío', () => {
    const html = renderToStaticMarkup(
      createElement(LaunchWorkModal, {
        open: true,
        token: 'tok',
        initialTab: 'link',
        onClose: () => {},
        onRunLaunched: () => {},
        onRefreshRuns: () => {},
        onLogout: () => {},
      }),
    )
    expect(html).toContain('id="launch-work-url"')
    expect(html).toContain('aria-required="true"')
    expect(html).toContain('disabled=""')
  })
})
