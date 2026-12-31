/// <reference types="vite/client" />
import { getDocument, PDFWorker, type PDFDocumentProxy, type PDFPageProxy } from 'pdfjs-dist/legacy/build/pdf.mjs'
import workerUrl from 'pdfjs-dist/legacy/build/pdf.worker.min.mjs?url'

const root = '../../node_modules/pdfjs-dist/'
const resources = import.meta.glob<string>([
  '../../node_modules/pdfjs-dist/cmaps/*.bcmap',
  '../../node_modules/pdfjs-dist/standard_fonts/*.{pfb,ttf}',
], { query: '?url&inline', import: 'default' })

class PdfTextResources {
  async fetch({ kind, filename }: { kind: string; filename: string }) {
    const folder = kind === 'cMapUrl' ? 'cmaps' : kind === 'standardFontDataUrl' ? 'standard_fonts' : ''
    const key = root + folder + '/' + filename
    const load = folder && Object.hasOwn(resources, key) ? resources[key] : undefined
    if (!load) throw new Error('Unsupported PDF resource')
    return decodeBase64((await load()).split(',', 2)[1])
  }
}

function decodeBase64(source: string) {
  return Uint8Array.from(atob(source), character => character.charCodeAt(0))
}

const maxPages = 1024
const maxText = 2 * 1024 * 1024
const maxPageText = 128 * 1024

export interface PdfText {
  pages: string[]
  count: number
  truncated: boolean
}

async function pageText(page: PDFPageProxy, limit: number) {
  const reader = page.streamTextContent().getReader()
  let length = 0
  const lines: string[] = []
  try {
    for (;;) {
      const { value, done } = await reader.read()
      if (done) return { text: lines.join('').trimEnd(), truncated: false }
      for (const item of value.items) {
        if (!('str' in item)) continue
        const text = item.str + (item.hasEOL ? '\n' : ' ')
        const remaining = limit - length
        lines.push(text.slice(0, remaining))
        if (text.length > remaining) return { text: lines.join('').trimEnd(), truncated: true }
        length += text.length
      }
    }
  } finally {
    void reader.cancel().catch(() => undefined)
    reader.releaseLock()
    page.cleanup()
  }
}

export async function readPdfText(bytes: ArrayBuffer | number[], signal: AbortSignal): Promise<PdfText> {
  signal.throwIfAborted()
  const data = bytes instanceof ArrayBuffer ? new Uint8Array(bytes) : Uint8Array.from(bytes)
  const port = new Worker(workerUrl, { type: 'module' })
  let worker: PDFWorker | undefined
  let task: ReturnType<typeof getDocument> | undefined

  let cancel: () => void = () => {}
  let failed: () => void = () => {}
  let timer: ReturnType<typeof setTimeout> | undefined
  const stop = new Promise<never>((_, reject) => {
    cancel = () => reject(signal.reason)
    failed = () => reject(new Error('Cannot start the PDF parser'))
    signal.addEventListener('abort', cancel, { once: true })
    port.addEventListener('error', failed, { once: true })
    timer = setTimeout(() => reject(new Error('PDF extraction timed out')), 20000)
  })
  async function extract(document: PDFDocumentProxy): Promise<PdfText> {
    const pages: string[] = []
    let remaining = maxText
    let truncated = document.numPages > maxPages
    for (let index = 1; index <= Math.min(document.numPages, maxPages); index++) {
      signal.throwIfAborted()
      if (remaining === 0) { truncated = true; break }
      const page = await pageText(await document.getPage(index), Math.min(remaining, maxPageText))
      pages.push(page.text)
      remaining -= page.text.length
      truncated ||= page.truncated
    }
    return { pages, count: document.numPages, truncated }
  }
  try {
    worker = PDFWorker.create({ port })
    task = getDocument({
      data, worker, BinaryDataFactory: PdfTextResources, useWorkerFetch: false, useWasm: false,
      useSystemFonts: false, disableFontFace: true, stopAtErrors: true, verbosity: 0,
    })
    return await Promise.race([task.promise.then(extract), stop])
  } finally {
    clearTimeout(timer)
    signal.removeEventListener('abort', cancel)
    port.removeEventListener('error', failed)
    void task?.destroy().catch(() => undefined)
    worker?.destroy()
    port.terminate()
  }
}
