// Agent 桌宠 · DeepSeek Harness 状态插件
// Forwards ONLY: event kind, the DSH event type name, the session id and this process id; plus, for the
// balance display, the account's wallet amounts (currency + number) and token counts of finished tasks.
// No prompts, messages, tool arguments, file paths or credentials leave DSH: the balance is read through
// DSH's own signed-in account service, so the login token never passes through this plugin.
import net from 'node:net'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'

export const name = 'agent-desktop-pet'
export const inject = ['sessions']

// AGENTPET_PIPE overrides the pipe name (tests only).
const PIPE = '\\\\.\\pipe\\' + (process.env.AGENTPET_PIPE || 'AgentDesktopPet.Events.v1')
const USER_QUESTION_TOOL = /(ask|request).*(user|question|approval)|exit.?plan.?mode/i

/** Maps a DSH session event to a canonical pet event kind, or null to ignore it. */
export function mapEvent(event) {
  const type = event && event.type
  const data = (event && event.data) || {}
  switch (type) {
    case 'turn/start':
    case 'step/start':
      return 'thinking'
    case 'tool/call': {
      const tool = String(data.name ?? data.toolName ?? '')
      return USER_QUESTION_TOOL.test(tool) ? 'waiting' : 'working'
    }
    case 'tool/result':
    case 'approval/decided':
      return 'working'
    case 'approval/asked':
      return 'waiting'
    case 'turn/end': {
      const kind = data.reason && data.reason.kind
      if (kind === 'completed') return 'done'
      if (kind === 'error' || kind === 'max-tokens') return 'error'
      return 'idle' // aborted / blocked
    }
    default:
      return null
  }
}

function sessionId(session) {
  return String((session && session.header && session.header.id) ?? (session && session.id) ?? '')
}

// One persistent connection keeps events in order. If the pet is not running, queued lines are dropped.
let sock = null
let connected = false
let queue = []

function send(line) {
  queue.push(line)
  if (queue.length > 50) queue = queue.slice(-50)
  if (connected) return flush()
  if (sock) return // connecting
  try {
    const s = net.connect(PIPE)
    sock = s
    s.on('connect', () => { if (sock === s) { connected = true; flush() } })
    s.on('error', () => { if (sock === s) { queue = []; detach() } }) // pet not running / gone
    s.on('close', () => { if (sock === s) detach() })
    s.unref() // never keep DSH alive because of us
  } catch { detach() }
}

function flush() {
  while (queue.length && sock && connected) sock.write(queue.shift())
}

function detach() {
  const s = sock
  sock = null
  connected = false
  if (s) { try { s.destroy() } catch {} }
}

/** Graceful close: pending writes are flushed before the pipe closes. */
export function closeConnection() {
  const s = sock
  sock = null
  connected = false
  if (s) { try { s.end() } catch {} }
}

// ---------- usage: account balance and token counts ----------
const BALANCE_EVERY_MS = 30 * 60 * 1000   // background refresh
const BALANCE_MIN_GAP_MS = 60 * 1000      // after a task at most once a minute
const AMOUNT = /^-?(\d+\.?\d*|\.\d+)(e[+-]?\d+)?$/i

/** Wallet rows → [{currency, balance}] with only a known currency and a numeric string; anything else dropped. */
export function wallets(rows) {
  if (!Array.isArray(rows)) return []
  const out = []
  for (const r of rows.slice(0, 8)) {
    const currency = r && String(r.currency ?? '')
    const balance = r && String(r.balance ?? r.amount ?? '')
    if (/^[A-Z]{3}$/.test(currency) && AMOUNT.test(balance)) out.push({ currency, balance })
  }
  return out
}

/** deepseekAccount.getBalance() result → {balance, bonus} or null (signed out / failed). Accepts {ok,value} wrappers too. */
export function balanceOf(result) {
  if (result && typeof result === 'object' && 'ok' in result) result = result.ok ? result.value : null
  if (!result || result.status !== 'ready') return null
  return { balance: wallets(result.value), bonus: wallets(result.bonusWallets) }
}

/** A step's usage object → token count (total if given, else the parts added up). */
export function tokensOf(usage) {
  if (!usage || typeof usage !== 'object') return 0
  const num = (...keys) => { for (const k of keys) if (typeof usage[k] === 'number' && usage[k] >= 0) return usage[k]; return 0 }
  const total = num('totalTokens', 'total_tokens')
  if (total > 0) return total
  return num('input', 'inputTokens', 'input_tokens', 'promptTokens', 'prompt_tokens')
    + num('output', 'outputTokens', 'output_tokens', 'completionTokens', 'completion_tokens')
    + num('cacheRead', 'cacheReadTokens') + num('cacheWrite', 'cacheWriteTokens')
}

let clientVersionCache = null
function clientVersion() {
  if (clientVersionCache) return clientVersionCache
  let v = process.env.DSH_CLIENT_VERSION || ''
  if (!v) {
    try {
      const f = path.join(os.homedir(), '.dsh', 'dsh-runtimes', 'dsh-primary-runtime', 'runtime.json')
      v = String(JSON.parse(fs.readFileSync(f, 'utf8')).desktopVersion || '')
    } catch {}
  }
  return (clientVersionCache = v || '0.2.1')
}

function sendUsage(extra, session) {
  send(JSON.stringify({
    v: 1, source: 'deepseek', kind: 'usage', session: session || '',
    pid: process.pid, chain: [], ts: new Date().toISOString(), ...extra,
  }) + '\n')
}

let account = null       // DSH's deepseekAccount service while it is available
let lastBalanceAt = 0
let balanceBusy = false

/** Reads the balance through DSH's account service and forwards the amounts. force: ignore the one-minute gap. */
export async function refreshBalance(force) {
  const svc = account
  if (!svc || typeof svc.getBalance !== 'function' || balanceBusy) return false
  if (!force && Date.now() - lastBalanceAt < BALANCE_MIN_GAP_MS) return false
  balanceBusy = true
  lastBalanceAt = Date.now()
  try {
    const meta = { version: clientVersion(), locale: 'zh-CN', timezoneOffsetSeconds: -new Date().getTimezoneOffset() * 60 }
    const b = balanceOf(await svc.getBalance(meta))
    if (!b) return false
    sendUsage({ balance: b.balance, bonus: b.bonus, hook: 'account/balance' })
    return true
  } catch { return false } finally { balanceBusy = false }
}

/** Test hook: install a fake account service. */
export function setAccountForTest(svc) { account = svc; lastBalanceAt = 0 }

export function apply(ctx) {
  if (typeof ctx.effect === 'function') ctx.effect(() => () => closeConnection())
  const last = new Map()
  const turnTokens = new Map()   // session id -> tokens of the running task

  // Only active while DSH offers its account service (signed-in DeepSeek account builds).
  if (typeof ctx.plugin === 'function') {
    try {
      ctx.plugin({
        name: 'agent-desktop-pet-balance',
        inject: ['deepseekAccount'],
        apply(sub) {
          account = sub.deepseekAccount
          const first = setTimeout(() => refreshBalance(true), 5000)
          const timer = setInterval(() => refreshBalance(true), BALANCE_EVERY_MS)
          first.unref?.(); timer.unref?.()
          const stop = () => { clearTimeout(first); clearInterval(timer); if (account === sub.deepseekAccount) account = null }
          if (typeof sub.effect === 'function') sub.effect(() => stop)
          else if (typeof sub.on === 'function') sub.on('dispose', stop)
        },
      })
    } catch {}
  }

  const emit = (session, kind, hook) => {
    const id = sessionId(session)
    // Only send changes; done/error are always sent because they are moments, not states.
    if (last.get(id) === kind && kind !== 'done' && kind !== 'error') return
    last.set(id, kind)
    send(JSON.stringify({
      v: 1, source: 'deepseek', kind, hook, session: id,
      pid: process.pid, chain: [], ts: new Date().toISOString(),
    }) + '\n')
  }

  ctx.on('session/event', (session, event) => {
    try {
      // Sub-agents run inside the same instance; only the top-level session drives the character.
      if (((session && session.header && session.header.delegationDepth) || 0) > 0) return
      const kind = mapEvent(event)
      if (kind) emit(session, kind, event.type)
      const id = sessionId(session)
      if (event && event.type === 'step/end') {
        const n = tokensOf(event.data && event.data.usage)
        if (n > 0) turnTokens.set(id, (turnTokens.get(id) || 0) + n)
      } else if (event && event.type === 'turn/end') {
        const n = turnTokens.get(id) || 0
        turnTokens.delete(id)
        if (n > 0) sendUsage({ tokens: n, hook: 'turn/end' }, id)
        refreshBalance(false)
      }
    } catch {}
  }, { global: true })

  ctx.on('session/disposed', (session) => {
    try {
      if (((session && session.header && session.header.delegationDepth) || 0) > 0) return
      emit(session, 'session_end', 'session/disposed')
      last.delete(sessionId(session))
    } catch {}
  }, { global: true })
}
