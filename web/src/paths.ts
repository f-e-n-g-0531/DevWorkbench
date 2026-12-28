// Format text only. These paths are not authority to open or modify anything.
export function clipboardPaths(root: string, paths: string[], full: boolean): string | null {
  const drive = /^[a-z]:[\\/]/i.test(root)
  const unc = root.startsWith('\\\\')
  const windows = drive || unc
  const unsafe = /[\x00-\x1f\x7f-\x9f\u2028\u2029]/
  const invalidPart = (part: string) => !part || part === '.' || part === '..' ||
    (windows && /[. ]$|[<>:"|?*]/.test(part))
  if (!paths.length) return null
  const base = windows ? root.replaceAll('/', '\\') : root
  const separator = windows ? '\\' : '/'
  if (full) {
    if (unsafe.test(root) || (!windows && !root.startsWith('/'))) return null
    const tail = base.slice(drive ? 3 : unc ? 2 : 1)
    const parts = tail ? tail.split(separator) : []
    if (parts.at(-1) === '') parts.pop()
    if ((unc && parts.length < 2) || parts.some(invalidPart)) return null
  }
  const prefix = base.endsWith(separator) ? base : base + separator
  const lines: string[] = []
  for (const path of paths) {
    if (path !== '.' && (unsafe.test(path) || path.includes('\\') || path.split('/').some(invalidPart))) return null
    if (!full) lines.push(path)
    else lines.push(path === '.' ? base : prefix + (windows ? path.replaceAll('/', '\\') : path))
  }
  return lines.join(windows ? '\r\n' : '\n')
}
