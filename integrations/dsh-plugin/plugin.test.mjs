// Run: node plugin.test.mjs   (any Node 18+, e.g. the one bundled with DeepSeek Harness)
// Loads the plugin with a fake cordis ctx, feeds DSH-shaped session events and checks what reaches the pipe.
import net from 'node:net'
import assert from 'node:assert/strict'

const pipeName = 'AgentPetPluginTest.' + process.pid
process.env.AGENTPET_PIPE = pipeName
const plugin = await import('./index.js')

// 1) pure mapping
const m = plugin.mapEvent
assert.equal(m({ type: 'turn/start' }), 'thinking')
assert.equal(m({ type: 'tool/call', data: { name: 'bash' } }), 'working')
assert.equal(m({ type: 'tool/call', data: { name: 'ask_user_question' } }), 'waiting')
assert.equal(m({ type: 'approval/asked' }), 'waiting')
assert.equal(m({ type: 'turn/end', data: { reason: { kind: 'completed' } } }), 'done')
assert.equal(m({ type: 'turn/end', data: { reason: { kind: 'error', error: { message: 'x' } } } }), 'error')
assert.equal(m({ type: 'turn/end', data: { reason: { kind: 'aborted' } } }), 'idle')
assert.equal(m({ type: 'assistant/message', data: { text: 'secret' } }), null)
assert.equal(m(undefined), null)

// 1b) usage helpers
assert.equal(plugin.tokensOf({ input: 100, output: 20, cacheRead: 5, cost: { total: 1 } }), 125)
assert.equal(plugin.tokensOf({ totalTokens: 900, input: 1 }), 900)
assert.equal(plugin.tokensOf(null), 0)
assert.deepEqual(plugin.wallets([{ currency: 'CNY', balance: '5.0000000000000000' }, { currency: 'CNY', balance: 'NaN' }, { currency: '<b>', balance: '1' }]),
  [{ currency: 'CNY', balance: '5.0000000000000000' }])
assert.equal(plugin.balanceOf({ status: 'failed' }), null)
assert.equal(plugin.balanceOf(null), null)
assert.deepEqual(plugin.balanceOf({ ok: true, value: { status: 'ready', value: [{ currency: 'CNY', balance: '12.5' }], bonusWallets: [{ currency: 'CNY', balance: '0E-16' }] } }),
  { balance: [{ currency: 'CNY', balance: '12.5' }], bonus: [{ currency: 'CNY', balance: '0E-16' }] })

// 2) wiring through a fake ctx to a real named pipe
const lines = []
const server = net.createServer((sock) => {
  let buf = ''
  sock.on('data', (d) => { buf += d })
  sock.on('end', () => { for (const l of buf.split('\n')) if (l) lines.push(JSON.parse(l)) })
})
await new Promise((r) => server.listen('\\\\.\\pipe\\' + pipeName, r))

const handlers = {}
const ctx = { on: (name, fn, opts) => { assert.equal(opts && opts.global, true); handlers[name] = fn } }
plugin.apply(ctx)
assert.ok(handlers['session/event'] && handlers['session/disposed'])

const main = { header: { id: 'sess-1', delegationDepth: 0 } }
const sub = { header: { id: 'sub-1', delegationDepth: 1 } }
const ev = handlers['session/event']
ev(main, { type: 'turn/start' })
ev(main, { type: 'step/start' })                 // same kind -> deduplicated
ev(main, { type: 'tool/call', data: { name: 'bash', input: { cmd: 'SECRET-CMD' } } })
ev(sub, { type: 'turn/end', data: { reason: { kind: 'error' } } }) // sub-agent -> ignored
ev(main, { type: 'user/message', data: { text: 'SECRET-PROMPT' } }) // unmapped -> ignored
ev(main, { type: 'step/end', data: { usage: { input: 1000, output: 200 } } })
ev(main, { type: 'step/end', data: { usage: { input: 3000, output: 300 } } })
let balanceCalls = 0
plugin.setAccountForTest({ getBalance: async (meta) => { balanceCalls++; assert.ok(meta.version && meta.locale); return { status: 'ready', value: [{ currency: 'CNY', balance: '8.20', token: 'SECRET-TOKEN' }], bonusWallets: [] } } })
ev(main, { type: 'turn/end', data: { reason: { kind: 'completed' } } })
await new Promise((r) => setTimeout(r, 100))
handlers['session/disposed'](main)

await new Promise((r) => setTimeout(r, 300))
plugin.closeConnection()
await new Promise((r) => setTimeout(r, 300))
server.close()

assert.deepEqual(lines.map((l) => l.kind), ['thinking', 'working', 'done', 'usage', 'usage', 'session_end'])
for (const l of lines) {
  assert.equal(l.v, 1); assert.equal(l.source, 'deepseek'); assert.equal(l.pid, process.pid)
  if (l.kind !== 'usage' || l.tokens) assert.equal(l.session, 'sess-1')
}
assert.equal(lines[3].tokens, 4500, 'tokens of the finished task')
assert.deepEqual(lines[4].balance, [{ currency: 'CNY', balance: '8.20' }])
assert.equal(balanceCalls, 1)
const raw = JSON.stringify(lines)
assert.ok(!raw.includes('SECRET'), 'no content forwarded')
console.log('dsh plugin: all checks passed (' + lines.length + ' events)')
