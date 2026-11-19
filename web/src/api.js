let csrf = ''
export const setCsrf = (v) => { csrf = v || '' }

export class ApiError extends Error {
  constructor(status, body) {
    super(body?.message || `请求失败（${status}）`)
    this.status = status
    this.code = body?.code || 'error'
    this.details = body?.details
  }
}

export async function api(method, url, body) {
  const headers = {}
  if (method !== 'GET') headers['X-CSRF-Token'] = csrf
  let payload
  if (body !== undefined) { headers['Content-Type'] = 'application/json'; payload = JSON.stringify(body) }
  const res = await fetch('/api/v1' + url, { method, headers, body: payload, credentials: 'same-origin' })
  const text = await res.text()
  let json = null
  try { json = text ? JSON.parse(text) : null } catch { json = { message: text } }
  if (!res.ok) {
    if (res.status === 401 && !url.startsWith('/auth/login')) window.dispatchEvent(new Event('yg-unauthorized'))
    throw new ApiError(res.status, json)
  }
  return json
}

export const get = (u) => api('GET', u)
export const post = (u, b = {}) => api('POST', u, b)
export const put = (u, b) => api('PUT', u, b)
export const patch = (u, b) => api('PATCH', u, b)
export const del = (u) => api('DELETE', u)

export async function upload(url, file, fields = {}) {
  const fd = new FormData()
  fd.append('file', file)
  for (const [k, v] of Object.entries(fields)) fd.append(k, v)
  const res = await fetch('/api/v1' + url, { method: 'POST', headers: { 'X-CSRF-Token': csrf }, body: fd, credentials: 'same-origin' })
  const json = await res.json().catch(() => null)
  if (!res.ok) throw new ApiError(res.status, json)
  return json
}

export const fmtTime = (s) => (s ? new Date(s).toLocaleString('zh-CN', { hour12: false }) : '')
export const fmtSize = (n) => (n > 1048576 ? (n / 1048576).toFixed(1) + ' MB' : n > 1024 ? (n / 1024).toFixed(0) + ' KB' : (n || 0) + ' B')

/**
 * 生成幂等键（Idempotency-Key）。
 *
 * `crypto.randomUUID()` 只在「安全上下文」存在（HTTPS，或 localhost/127.0.0.1）。
 * 用内网 IP + 明文 HTTP 访问（如 http://<内网地址>:8080）时它不在 window.crypto 上，
 * 直接调用会抛 `crypto.randomUUID is not a function`，导致发不出消息。
 * 此时降级为 getRandomValues 拼装 v4 —— 幂等键只要求唯一，不要求密码学强度。
 */
export function uuidv4() {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') return crypto.randomUUID()
  const b = new Uint8Array(16)
  if (typeof crypto !== 'undefined' && typeof crypto.getRandomValues === 'function') crypto.getRandomValues(b)
  else for (let i = 0; i < 16; i++) b[i] = Math.floor(Math.random() * 256)
  b[6] = (b[6] & 0x0f) | 0x40
  b[8] = (b[8] & 0x3f) | 0x80
  const h = [...b].map((x) => x.toString(16).padStart(2, '0')).join('')
  return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`
}
