import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { describe, expect, it } from 'vitest'
import { DiagnosticScreen } from '../components/DiagnosticScreen'
import { LoginScreen } from '../components/LoginScreen'
import { SetupWizard } from '../components/SetupWizard'
import type { SetupStatusResponse } from '../api/generated'

function makeStatus(overrides: Partial<SetupStatusResponse> = {}): SetupStatusResponse {
  return {
    ready: false,
    setupEligible: true,
    docker: {
      ok: false,
      state: 'closed',
      title: 'Docker está cerrado',
      action: 'Abre Docker Desktop y espera a que diga «Engine running». Seguimos solos.',
      technicalDetail: 'Docker no responde en npipe://./pipe/docker_engine',
    },
    ai: {
      ok: false,
      provider: null,
      title: 'Falta tu clave de IA',
      action: 'Elige un proveedor y pega tu clave.',
    },
    gitHub: {
      ok: false,
      appConnected: false,
      installed: false,
      ownerLogin: null,
      title: 'Conectar GitHub',
      action: 'Crea tu App de GitHub en un clic.',
    },
    ...overrides,
  }
}

describe('asistente de primera vez en 3 pasos (10.7)', () => {
  it('muestra el paso 1 (Docker cerrado) con barra de progreso y detalles técnicos plegados', () => {
    const html = renderToStaticMarkup(
      createElement(SetupWizard, {
        token: '__session__',
        initialStatus: makeStatus(),
        initialStep: 1,
        onFinish: () => {},
        onExit: () => {},
        onLogout: () => {},
      }),
    )
    expect(html).toContain('Paso 1 · Docker')
    expect(html).toContain('Abre Docker Desktop y espera a que diga «Engine running». Seguimos solos.')
    expect(html).toContain('<summary>Detalles técnicos</summary>')
    expect(html).toContain('npipe://./pipe/docker_engine')
  })

  it('muestra Docker funcionando cuando ok es true', () => {
    const html = renderToStaticMarkup(
      createElement(SetupWizard, {
        token: '__session__',
        initialStatus: makeStatus({
          docker: {
            ok: true,
            state: 'ready',
            title: 'Docker funciona',
            action: 'Listo.',
            technicalDetail: null,
          },
        }),
        initialStep: 1,
        onFinish: () => {},
        onExit: () => {},
        onLogout: () => {},
      }),
    )
    expect(html).toContain('✓ Docker funciona')
  })

  it('muestra el paso 2 (Clave de IA) con los 3 proveedores y enlace ¿Dónde la consigo?', () => {
    const html = renderToStaticMarkup(
      createElement(SetupWizard, {
        token: '__session__',
        initialStatus: makeStatus(),
        initialStep: 2,
        onFinish: () => {},
        onExit: () => {},
        onLogout: () => {},
      }),
    )
    expect(html).toContain('Paso 2 · Clave de IA')
    expect(html).toContain('Anthropic (Claude)')
    expect(html).toContain('OpenAI (GPT)')
    expect(html).toContain('Ollama local')
    expect(html).toContain('¿Dónde la consigo?')
  })

  it('muestra el paso 3 (GitHub) con el botón Conectar GitHub', () => {
    const html = renderToStaticMarkup(
      createElement(SetupWizard, {
        token: '__session__',
        initialStatus: makeStatus(),
        initialStep: 3,
        onFinish: () => {},
        onExit: () => {},
        onLogout: () => {},
      }),
    )
    expect(html).toContain('Paso 3 · GitHub')
    expect(html).toContain('Conectar GitHub')
  })

  it('muestra la pantalla final Todo listo con sus dos botones', () => {
    const html = renderToStaticMarkup(
      createElement(SetupWizard, {
        token: '__session__',
        initialStatus: makeStatus({ ready: true }),
        initialStep: 'done',
        onFinish: () => {},
        onExit: () => {},
        onLogout: () => {},
      }),
    )
    expect(html).toContain('Todo listo 🎉')
    expect(html).toContain('A partir de ahora entra con GitHub.')
    expect(html).toContain('Lanzar mi primer trabajo')
    expect(html).toContain('Ver cómo funciona')
  })
})

describe('pantalla de acceso y diagnóstico sin jerga (10.7)', () => {
  it('muestra «Falta un paso en GitHub» cuando Redirect URI no coincide y «Acceso de emergencia» plegado', () => {
    const html = renderToStaticMarkup(
      createElement(LoginScreen, {
        notice: null,
        githubConnected: true,
        redirectUriMismatch: true,
        expectedRedirectUri: 'http://localhost:5000/api/auth/github/callback',
        appSettingsUrl: 'https://github.com/settings/apps/mi-app',
        onConfirmRedirectUri: () => {},
        onAuthenticated: () => {},
      }),
    )
    expect(html).toContain('Falta un paso en GitHub')
    expect(html).toContain('Redirect URI')
    expect(html).toContain('http://localhost:5000/api/auth/github/callback')
    expect(html).toContain('Ya lo he hecho')
    expect(html).toContain('<summary>Acceso de emergencia</summary>')
  })

  it('DiagnosticScreen oculta la jerga dentro de Detalles técnicos plegados', () => {
    const html = renderToStaticMarkup(
      createElement(DiagnosticScreen, {
        reasons: ['Docker no responde en npipe://./pipe/docker_engine'],
        details: [
          {
            code: 'docker_closed',
            title: 'Docker está cerrado',
            action: 'Abre Docker Desktop y espera a que diga «Engine running». Seguimos solos.',
            actionKind: 'open_docker',
            technicalDetail: 'Docker no responde en npipe://./pipe/docker_engine (--group-add)',
          },
        ],
      }),
    )
    expect(html).toContain('Docker está cerrado')
    expect(html).toContain('<summary>Detalles técnicos</summary>')
    expect(html).toContain('Copiar')
    const outsideDetails = html.split('<details')[0]
    expect(outsideDetails).not.toContain('npipe')
    expect(outsideDetails).not.toContain('--group-add')
  })
})
