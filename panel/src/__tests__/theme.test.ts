import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { describe, expect, it } from 'vitest'
import { BrandMark } from '../components/BrandMark'
import { resolveTheme } from '../theme'

describe('identidad visual y tema (10.4)', () => {
  it('renderiza el logotipo SVG propio con atributos accesibles', () => {
    const html = renderToStaticMarkup(createElement(BrandMark, { size: 32 }))
    expect(html).toContain('<svg')
    expect(html).toContain('aria-hidden="true"')
    expect(html).toContain('brand-mark-c')
    expect(html).toContain('brand-mark-branch')
  })

  it('resuelve el tema explícito cuando no es system', () => {
    expect(resolveTheme('light')).toBe('light')
    expect(resolveTheme('dark')).toBe('dark')
  })
})
