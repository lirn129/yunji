import { marked } from 'marked'
import DOMPurify from 'dompurify'

marked.setOptions({
  gfm: true,
  breaks: true,
})

/** Markdown → 安全 HTML。所有内容都按不可信处理，强制消毒。 */
export function renderMarkdown(source: string): string {
  const raw = marked.parse(source ?? '') as string
  return DOMPurify.sanitize(raw, {
    USE_PROFILES: { html: true },
    ADD_ATTR: ['target', 'rel'],
  })
}
