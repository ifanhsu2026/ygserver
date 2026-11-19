<script setup>
import { ref, reactive, computed, onMounted } from 'vue'
import { get, post, put, del } from '../api'
import { useAuth } from '../store'

const auth = useAuth()
const list = ref([]); const meta = ref({ tools: [], skills: [], standards: [], users: [] }); const models = ref([]); const temps = ref([])
const show = ref(false); const editing = ref(null); const tab = ref('basic'); const err = ref(''); const f = reactive({}); const view = ref('agents')
const catName = { ReadOnly: '只读', readOnly: '只读', WorkspaceWrite: '工作区写', workspaceWrite: '工作区写', DestructiveFile: '破坏性文件（需确认）', destructiveFile: '破坏性文件（需确认）', StageChange: '阶段变更（需确认）', stageChange: '阶段变更（需确认）', AgentManagement: 'Agent 管理', agentManagement: 'Agent 管理', ExternalCommunication: '对外通信（需确认）', externalCommunication: '对外通信（需确认）', SystemControl: '系统控制（需确认）', systemControl: '系统控制（需确认）', OnDemandDispatch: '按需调度', onDemandDispatch: '按需调度' }
const groups = computed(() => { const g = {}; for (const t of meta.value.tools) (g[t.category] ||= []).push(t); return g })
// 技能 / 规范按前缀分组：平铺四十多项没法看
const SKILL_PREFIX = { G: '获取', R: '阅读', A: '分析', W: '生成', Q: '检查', B: '辅助', Z: '专业' }
const STD_PREFIX = { N: '内容', X: '表达', F: '格式', E: '证据', D: '交付' }
const AXES = [{ key: 'drive', label: '驱动' }, { key: 'style', label: '风格' }, { key: 'risk', label: '风险' }, { key: 'free', label: '自由' }]
const pRank = (p, map) => { const i = Object.keys(map).indexOf(p); return i < 0 ? 99 : i }
const skillGroups = computed(() => {
  const g = {}
  for (const s of meta.value.skills || []) { const p = (s.id || '').slice(0, 1); (g[p] ||= []).push(s) }
  return Object.keys(g).sort((a, b) => pRank(a, SKILL_PREFIX) - pRank(b, SKILL_PREFIX)).map(p => ({ prefix: p, items: g[p] }))
})
const standardGroups = computed(() => {
  const g = {}
  for (const s of meta.value.standards || []) { const p = s.prefix || (s.id || '').slice(0, 1); (g[p] ||= []).push(s) }
  return Object.keys(g).sort((a, b) => pRank(a, STD_PREFIX) - pRank(b, STD_PREFIX)).map(p => ({ prefix: p, items: g[p] }))
})
const souls = ref([]); const soulsLoaded = ref(false); const soulErr = ref('')
const soulAxis = (id) => souls.value.find(s => s.id === id)?.axis || ''
const soulsOnAxis = (axis) => souls.value.filter(s => s.axis === axis && s.enabled)
const soulOnAxis = (axis) => (f.soulIds || []).find(id => soulAxis(id) === axis) || ''
const soulOf = (axis) => souls.value.find(s => s.id === soulOnAxis(axis))
// 同轴互斥：选中新的一条，同轴旧的那条自动取消
function pickSoul(axis, id) {
  const keep = (f.soulIds || []).filter(x => soulAxis(x) !== axis)
  if (id) keep.push(id)
  f.soulIds = keep
  soulErr.value = ''
}
// 已停用或已删除的性格条目不能再被 Agent 引用（服务端也会拒），打开编辑时清掉
function reconcileSouls() {
  if (!soulsLoaded.value) return
  const usable = souls.value.filter(s => s.enabled).map(s => s.id)
  const dropped = (f.soulIds || []).filter(id => !usable.includes(id))
  if (dropped.length) { f.soulIds = (f.soulIds || []).filter(id => usable.includes(id)); auth.notify('已移除不可用的性格绑定：' + dropped.join('、')) }
}
const blank = () => ({ name: '', avatar: '', description: '', kind: 'llm', isMain: false, visibility: 'all', visibleToUsers: [], status: 'draft', soul: '', soulIds: [], skillIds: [], standardIds: [], enabledToolIds: [], onDemandTools: false, directToolIds: [], acceptanceCriteria: [], bindingMode: 'fixed', modelIds: [], defaultModelId: null, params: {}, maxToolIterations: null, idleTimeoutSec: null, loopThreshold: null, projectAware: false })

// 验收标准：数组 ↔ 文本（一行一条）
const criteriaText = computed({
  get: () => (f.acceptanceCriteria || []).join('\n'),
  set: (v) => { f.acceptanceCriteria = String(v || '').split('\n').map(x => x.trim()).filter(x => x.length > 0) },
})

// 核心直调工具：核心 10 + 交付类（后端 OnDemandPolicy 同一份定义）
const coreSet = computed(() => new Set([...(meta.value.coreTools || []), ...(meta.value.alwaysDirect || [])]))
const isCore = (n) => coreSet.value.has(n)
const isDirect = (n) => isCore(n) || (f.directToolIds || []).includes(n)
function toggleDirect(name) {
  const arr = f.directToolIds || (f.directToolIds = [])
  const i = arr.indexOf(name)
  i < 0 ? arr.push(name) : arr.splice(i, 1)
}
// 白名单里被勾选的工具（按需模式下要在这里挑「直调 / 按需」）
const enabledTools = computed(() => (meta.value.tools || []).filter(t => (f.enabledToolIds || []).includes(t.name)))
const onDemandTools = computed(() => enabledTools.value.filter(t => !isDirect(t.name)))
const directExtra = computed(() => enabledTools.value.filter(t => isDirect(t.name) && !isCore(t.name)))
const directCost = computed(() => {
  let n = 0
  for (const t of enabledTools.value) n += t.name.length + (t.description || '').length + 120
  return n
})

async function load() { list.value = await get('/admin/agents'); models.value = await get('/admin/models'); temps.value = await get('/admin/agents/temp-candidates') }
function open(a) { editing.value = a || null; for (const k of Object.keys(f)) delete f[k]; Object.assign(f, blank(), JSON.parse(JSON.stringify(a || {}))); f.params ||= {}; f.skillIds ||= []; f.standardIds ||= []; f.soulIds ||= []; f.enabledToolIds ||= []; f.directToolIds ||= []; f.acceptanceCriteria ||= []; reconcileSouls(); tab.value = 'basic'; err.value = ''; soulErr.value = ''; show.value = true }
function toggleIn(arr, v) { const i = arr.indexOf(v); i < 0 ? arr.push(v) : arr.splice(i, 1) }
async function save(status) {
  err.value = ''; soulErr.value = ''
  const body = { ...f, status: status || f.status, maxToolIterations: f.maxToolIterations ? +f.maxToolIterations : null, idleTimeoutSec: f.idleTimeoutSec ? +f.idleTimeoutSec : null, loopThreshold: f.loopThreshold != null && f.loopThreshold !== '' ? +f.loopThreshold : null }
  if (!body.defaultModelId) body.defaultModelId = null
  body.soulIds = [...(f.soulIds || [])]
  // 前端拦截：同轴互斥先自检一次，冲突就拦下不保存（服务端还会再挡一次）
  try {
    const chk = await post('/admin/resources/souls/check', { soulIds: body.soulIds })
    if (!chk.ok) {
      const msg = [...(chk.conflicts || []), ...(chk.missing || []).map(x => `性格条目不存在：${x}`)].join('；') || '性格绑定校验未通过'
      soulErr.value = msg; err.value = msg; return
    }
  } catch (e) { err.value = e.message; return }
  try { editing.value ? await put(`/admin/agents/${editing.value.id}`, body) : await post('/admin/agents', body); show.value = false; await load() } catch (e) { err.value = e.message }
}
async function act(a, verb) { try { await post(`/admin/agents/${a.id}/${verb}`); await load() } catch (e) { auth.notify(e.message) } }
async function remove(a) { if (!confirm(`删除 Agent「${a.name}」？已有对话保留历史但不能继续发送。`)) return; try { await del(`/admin/agents/${a.id}`); load() } catch (e) { auth.notify(e.message) } }
async function reset(a) { if (confirm('恢复为预置版本？当前修改将被覆盖（版本号递增）')) { await post(`/admin/agents/${a.id}/reset-to-preset`); load() } }
async function promote(a) { await post(`/admin/agents/${a.id}/promote`); auth.notify('已晋升为草稿 Agent'); load() }
async function loadSouls() {
  try { souls.value = await get('/admin/resources/souls'); soulsLoaded.value = true }
  catch (e) { auth.notify('性格列表加载失败：' + e.message) }
}
onMounted(async () => { meta.value = await get('/admin/agents/meta'); await load(); await loadSouls() })
const st = { draft: '草稿', published: '已发布', disabled: '已停用' }
</script>

<template>
  <div style="padding:16px;max-width:1200px;margin:0 auto" class="col">
    <div class="row"><h2 style="margin:0">Agent 管理</h2><button class="primary right" @click="open()">+ 新增 Agent</button></div>
    <nav class="tabs"><button :class="{ on: view === 'agents' }" @click="view = 'agents'">Agent</button><button :class="{ on: view === 'temps' }" @click="view = 'temps'">临时子 Agent 候选 ({{ temps.length }})</button></nav>
    <div v-if="view === 'agents'" class="card" style="overflow:auto"><table><thead><tr><th>名称</th><th>类型</th><th>状态</th><th>可见</th><th>模型</th><th>版本</th><th></th></tr></thead><tbody>
      <tr v-for="a in list" :key="a.id"><td><b>{{ a.name }}</b> <span v-if="a.isMain" class="tag">主 Agent</span> <span v-if="a.projectAware" class="tag">项目感知</span><div class="small muted">{{ a.description }}</div></td>
        <td>{{ a.presetKey ? '预置' : '自建' }}</td><td><span class="tag" :class="a.status === 'published' ? 'ok' : a.status === 'disabled' ? 'bad' : 'warn'">{{ st[a.status] }}</span></td>
        <td class="small">{{ { all: '所有人', users: '指定用户', hidden: '仅被委派' }[a.visibility] }}</td>
        <td class="small">{{ a.bindingMode === 'userSelectable' ? `用户可选(${a.modelIds.length})` : (models.find((m) => m.id === (a.defaultModelId || a.modelIds[0]))?.name || '默认模型') }}</td><td>v{{ a.version }}</td>
        <td style="white-space:nowrap"><button class="link" @click="open(a)">编辑</button><button v-if="a.status !== 'published'" class="link" @click="act(a, 'publish')">发布</button><button v-else class="link" @click="act(a, 'disable')">停用</button>
          <button v-if="a.presetKey" class="link" @click="reset(a)">恢复预置</button><button class="link danger" @click="remove(a)">删除</button></td></tr></tbody></table></div>
    <div v-else class="card"><div class="muted small">主 Agent 在任务中临时组装的子 Agent（任务结束后不出现在用户列表）。反复被使用的可以人工晋升为正式 Agent。</div>
      <table><tbody><tr v-for="t in temps" :key="t.name"><td>{{ t.name }}</td><td>{{ t.count }} 次</td><td class="small muted">{{ t.latest.description }}</td><td><button class="link" @click="promote(t.latest)">晋升为草稿</button></td></tr><tr v-if="!temps.length"><td class="muted">暂无</td></tr></tbody></table></div>

    <div v-if="show" class="modal-bg" @click.self="show = false"><form class="modal col" style="width:min(860px,96vw)" @submit.prevent="save()">
      <h3 style="margin:0">{{ editing ? `编辑 ${editing.name}（v${editing.version}）` : '新增 Agent' }}</h3>
      <nav class="tabs"><button v-for="[k, l] in [['basic', '基本'], ['prompt', '提示词'], ['cap', '能力'], ['model', '模型'], ['run', '执行']]" :key="k" type="button" :class="{ on: tab === k }" @click="tab = k">{{ l }}</button></nav>
      <div v-show="tab === 'basic'" class="col"><label class="f"><span>名称</span><input v-model="f.name" required /></label><label class="f"><span>描述（用于用户选择和子 Agent 检索）</span><input v-model="f.description" /></label>
        <div class="row wrap"><label><input v-model="f.isMain" type="checkbox" style="width:auto" /> 主 Agent（可委派、可临时组装子 Agent）</label><label><input v-model="f.projectAware" type="checkbox" style="width:auto" /> 项目感知（开放项目工具并注入快照）</label></div>
        <label class="f"><span>可见范围</span><select v-model="f.visibility"><option value="all">所有用户</option><option value="users">指定用户</option><option value="hidden">仅作为子 Agent 被委派</option></select></label>
        <div v-if="f.visibility === 'users'" class="row wrap"><label v-for="u in meta.users" :key="u.id"><input type="checkbox" style="width:auto" :checked="f.visibleToUsers.includes(u.id)" @change="toggleIn(f.visibleToUsers, u.id)" /> {{ u.name }}（{{ u.login }}）</label></div>
        <label class="f"><span>验收标准（完成门影子模式，一行一条）</span><textarea v-model="criteriaText" rows="3" placeholder="例如：报告含市场规模与来源&#10;结论区分事实与假设"></textarea></label>
        <div class="muted small">填了之后，任务结束时会用**一次独立调用**逐条核对，结果写进运行目录（completion-gate.json）并显示提示，但**不拦截、不驳回**——先量误报率，再谈拦截。</div>
      </div>
      <div v-show="tab === 'prompt'" class="col">
        <label class="f"><span>系统指令（自由文本）</span><textarea v-model="f.soul" rows="14"></textarea></label>
        <div class="muted small">结构化性格请用下面的性格绑定</div>
        <div class="card col"><strong>性格绑定</strong>
          <div class="muted small">同一性格轴只能给一个 Agent 绑定一条：同轴两条会让 Agent 自相矛盾。保存前会调用服务端校验，冲突则拦下不保存。</div>
          <div v-for="a in AXES" :key="a.key" class="row wrap">
            <label class="f" style="width:64px"><span>{{ a.label }}</span></label>
            <select class="grow" style="min-width:180px" :value="soulOnAxis(a.key)" @change="pickSoul(a.key, $event.target.value)">
              <option value="">（不绑定）</option>
              <option v-for="s in soulsOnAxis(a.key)" :key="s.id" :value="s.id" :title="s.summary">{{ s.name }}</option>
            </select>
            <span v-if="soulOf(a.key)" class="muted small grow">{{ a.label }}轴 · {{ soulOf(a.key).summary }}</span>
          </div>
          <div v-if="soulErr" class="err">{{ soulErr }}</div>
        </div>
      </div>
      <div v-show="tab === 'cap'" class="col">
        <div v-for="(ts, c) in groups" :key="c"><strong>{{ catName[c] || c }}</strong><div class="row wrap small"><label v-for="t in ts" :key="t.name" :title="t.description"><input type="checkbox" style="width:auto" :checked="f.enabledToolIds?.includes(t.name)" @change="toggleIn(f.enabledToolIds, t.name)" /> {{ t.name }}</label></div></div>
        <strong>按需工具模式</strong>
        <div class="muted small">勾选后，白名单内的工具分成「直调」与「按需目录」：按需目录里的工具由模型用 search_tools → load_tools → invoke_tool 取用，契约不占常驻上下文。核心 10 工具与交付类工具（generate_document / attach_file / read_tool_output）始终直调。权限边界不变，白名单之外的工具仍然拿不到。</div>
        <label class="row" style="gap:6px"><input type="checkbox" style="width:auto" :checked="f.onDemandTools" @change="f.onDemandTools = $event.target.checked" /> 启用按需工具模式</label>
        <div v-if="f.onDemandTools" class="card">
          <div class="muted small">直调 {{ enabledTools.filter(isCore).length + directExtra.length }} 个 · 按需 {{ onDemandTools.length }} 个 · 直调契约估算 {{ directCost }} 字符</div>
          <div class="row wrap small"><label v-for="t in enabledTools" :key="t.name" :title="t.description"><input type="checkbox" style="width:auto" :disabled="isCore(t.name)" :checked="isDirect(t.name)" @change="toggleDirect(t.name)" /> {{ t.name }}<span v-if="isCore(t.name)" class="muted">（核心）</span></label></div>
        </div>
        <strong>技能</strong>
        <div class="muted small">按前缀分组勾选。只勾 Agent 真正需要的技能，勾多了会稀释提示词。</div>
        <details v-for="g in skillGroups" :key="g.prefix" class="card">
          <summary>{{ SKILL_PREFIX[g.prefix] || g.prefix }}（{{ g.items.length }}）</summary>
          <div class="row wrap small"><label v-for="s in g.items" :key="s.id" :title="s.summary"><input type="checkbox" style="width:auto" :checked="f.skillIds.includes(s.id)" @change="toggleIn(f.skillIds, s.id)" /> {{ s.id }} {{ s.name }}</label></div>
        </details>
        <span v-if="!skillGroups.length" class="muted">resources/skills 下暂无技能</span>
        <strong>规范</strong>
        <div class="muted small">规范决定交付物长相，勾多了会让 Agent 反复自检。</div>
        <details v-for="g in standardGroups" :key="g.prefix" class="card">
          <summary>{{ STD_PREFIX[g.prefix] || g.prefix }}（{{ g.items.length }}）</summary>
          <div class="row wrap small"><label v-for="s in g.items" :key="s.id" :title="s.summary"><input type="checkbox" style="width:auto" :checked="f.standardIds.includes(s.id)" @change="toggleIn(f.standardIds, s.id)" /> {{ s.id }} {{ s.name }}</label></div>
        </details>
        <span v-if="!standardGroups.length" class="muted">resources/standards 下暂无规范</span>
      </div>
      <div v-show="tab === 'model'" class="col">
        <label class="f"><span>绑定方式</span><select v-model="f.bindingMode"><option value="fixed">固定模型（用户不可选）</option><option value="userSelectable">用户可在候选中切换</option></select></label>
        <div class="col"><span class="muted small">候选模型（固定模式取默认模型；不选则用系统默认模型）</span><div class="row wrap"><label v-for="m in models" :key="m.id"><input type="checkbox" style="width:auto" :checked="f.modelIds.includes(m.id)" @change="toggleIn(f.modelIds, m.id)" /> {{ m.name }}</label></div></div>
        <label class="f"><span>默认模型</span><select v-model="f.defaultModelId"><option :value="null">（第一个候选 / 系统默认）</option><option v-for="m in models" :key="m.id" :value="m.id">{{ m.name }}</option></select></label>
        <div class="row"><label class="f grow"><span>温度</span><input v-model.number="f.params.temperature" type="number" step="0.1" /></label><label class="f grow"><span>top_p</span><input v-model.number="f.params.topP" type="number" step="0.05" /></label>
          <label class="f grow"><span>最大输出 tokens</span><input v-model.number="f.params.maxTokens" type="number" /></label><label class="f grow"><span>推理档位</span><select v-model="f.params.reasoningEffort"><option :value="null">模型默认</option><option value="none">关闭</option><option value="low">low</option><option value="medium">medium</option><option value="high">high</option></select></label></div></div>
      <div v-show="tab === 'run'" class="col"><div class="muted small">留空表示跟随「系统」页的全局默认值。</div>
        <div class="row"><label class="f grow"><span>最大工具迭代数</span><input v-model="f.maxToolIterations" type="number" /></label><label class="f grow"><span>空转超时(秒)</span><input v-model="f.idleTimeoutSec" type="number" /></label><label class="f grow"><span>死循环阈值（0 关闭）</span><input v-model="f.loopThreshold" type="number" /></label></div></div>
      <div v-if="err" class="err">{{ err }}</div>
      <div class="row"><button class="primary">保存</button><button v-if="f.status !== 'published'" type="button" @click="save('published')">保存并发布</button><button type="button" @click="show = false">取消</button></div></form></div>
  </div>
</template>
