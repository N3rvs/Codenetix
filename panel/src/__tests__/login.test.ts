import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { describe, expect, it } from 'vitest'
import { describeAuthReturn, gitHubCallbackUrl, stripAuthReturnParams } from '../api/client'
import { AccessSettings, parseAllowedUsersInput } from '../components/AccessSettings'
import { CallbackUrlHelp } from '../components/GitHubConnection'
import { LoginScreen } from '../components/LoginScreen'

describe('pantalla de acceso con GitHub (10.6)', () => {
  it('muestra logo, frase, botón Entrar con GitHub y opción plegada de token cuando GitHub está conectado', () => {
    const html = renderToStaticMarkup(
      createElement(LoginScreen, {
        notice: null,
        githubConnected: true,
        onAuthenticated: () => {},
      }),
    )
    expect(html).toContain('CodeNetix')
    expect(html).toContain('Del aviso a la pull request, con control')
    expect(html).toContain('href="/api/auth/github/login"')
    expect(html).toContain('Entrar con GitHub')
    expect(html).toContain('<summary>Acceso de emergencia</summary>')
    expect(html).toContain('id="admin-token-input"')
  })

  it('explica en una línea que hay que entrar con token la primera vez si GitHub aún no está conectado', () => {
    const html = renderToStaticMarkup(
      createElement(LoginScreen, {
        notice: null,
        githubConnected: false,
        onAuthenticated: () => {},
      }),
    )
    expect(html).toContain('GitHub aún no está conectado: entra con el acceso de emergencia la primera vez.')
    expect(html).not.toContain('href="/api/auth/github/login"')
    expect(html).toContain('id="admin-token-input"')
  })

  it('muestra el aviso de acceso denegado o error recibido', () => {
    const html = renderToStaticMarkup(
      createElement(LoginScreen, {
        notice: 'No tienes acceso a este CodeNetix. Pide acceso a octocat.',
        githubConnected: true,
        onAuthenticated: () => {},
      }),
    )
    expect(html).toContain('role="alert"')
    expect(html).toContain('No tienes acceso a este CodeNetix. Pide acceso a octocat.')
  })

  it('describe y limpia los parámetros de retorno OAuth de la URL', () => {
    expect(describeAuthReturn('?auth=denied&owner=octocat')).toBe(
      'No tienes acceso a este CodeNetix. Pide acceso a octocat.',
    )
    expect(describeAuthReturn('?auth=error&reason=state')).toContain('caducó')
    expect(describeAuthReturn('?auth=error&reason=callback', 'http://localhost:5000')).toContain(
      'añade como Callback URL: http://localhost:5000/api/auth/github/callback',
    )
    expect(gitHubCallbackUrl('http://localhost:5000/')).toBe('http://localhost:5000/api/auth/github/callback')
    const help = renderToStaticMarkup(createElement(CallbackUrlHelp, { origin: 'https://panel.example' }))
    expect(help).toContain('https://panel.example/api/auth/github/callback')
    expect(help).toContain('Copiar')
    expect(stripAuthReturnParams('http://localhost:5000/?auth=denied&owner=octocat&tab=1')).toBe('/?tab=1')
  })
})

describe('gestión de acceso en Configuración (10.6)', () => {
  it('permite editar usuarios y organización solo cuando canEdit es true', () => {
    const editableHtml = renderToStaticMarkup(
      createElement(AccessSettings, {
        token: 'tok',
        onLogout: () => {},
        initialPolicy: {
          ownerLogin: 'octocat',
          allowedUsers: ['alice'],
          allowedOrganization: 'acme-org',
          canEdit: true,
        },
      }),
    )
    expect(editableHtml).toContain('Propietaria: @octocat')
    expect(editableHtml).toContain('id="access-allowed-users"')
    expect(editableHtml).toContain('id="access-allowed-org"')
    expect(editableHtml).toContain('Guardar acceso')

    const readOnlyHtml = renderToStaticMarkup(
      createElement(AccessSettings, {
        token: 'tok',
        onLogout: () => {},
        initialPolicy: {
          ownerLogin: 'octocat',
          allowedUsers: ['alice'],
          allowedOrganization: null,
          canEdit: false,
        },
      }),
    )
    expect(readOnlyHtml).toContain('Solo')
    expect(readOnlyHtml).toContain('@octocat')
    expect(readOnlyHtml).not.toContain('Guardar acceso')
  })

  it('muestra el campo Propietaria solo con token y avisa si no hay propietaria', () => {
    const withToken = renderToStaticMarkup(
      createElement(AccessSettings, {
        token: 'tok',
        onLogout: () => {},
        initialPolicy: {
          ownerLogin: null,
          allowedUsers: [],
          allowedOrganization: null,
          canEdit: true,
          canEditOwner: true,
        },
      }),
    )
    expect(withToken).toContain('id="access-owner"')
    expect(withToken).toContain('Propietaria (usuario de GitHub)')
    expect(withToken).toContain('No hay propietaria')
    expect(withToken).toContain('permiso Members (lectura)')

    const withSession = renderToStaticMarkup(
      createElement(AccessSettings, {
        token: 'tok',
        onLogout: () => {},
        initialPolicy: {
          ownerLogin: 'octocat',
          allowedUsers: [],
          allowedOrganization: null,
          canEdit: true,
          canEditOwner: false,
        },
      }),
    )
    expect(withSession).not.toContain('id="access-owner"')
    expect(withSession).not.toContain('No hay propietaria')
  })

  it('parseAllowedUsersInput limpia comas, espacios y arrobas', () => {
    expect(parseAllowedUsersInput(' @alice, bob  @carol ')).toEqual(['alice', 'bob', 'carol'])
  })
})
