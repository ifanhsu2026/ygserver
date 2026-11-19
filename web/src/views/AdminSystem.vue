<script setup>
import { ref, reactive, computed, onMounted } from 'vue'
import { get, post, put, fmtTime, fmtSize } from '../api'
import { useAuth } from '../store'

const auth = useAuth(); const tab = ref('overview')
const sys = ref(null); const storage = ref(null); const runs = ref([]); const usage = ref(null); const audit = ref([]); const s = ref(null)
const search = reactive({ provider: 'none', baseUrl: '', keys: '', searchDepth: 'basic', includeAnswer: false, includeRawContent: false, maxResults: 10, keyCycleLimit: 100, researchLibrary: false })
const err = ref('')

// 数据目录选择器状态
const pickerOpen = ref(false)
const pickerLoading = ref(false)
const pickerErr = ref('')
const switching = ref(false)
const switchStatus = ref('')
const browseState = ref({ path: '', parent: '', canSelect: false, validationError: '', hasSystemDb: false, isCurrent: false, drives: [], directories: [] })
const pickerForm = reactive({ targetDir: '', newFolderName: '', copyCurrent: true, restartNow: true })

const BASE = { maxIterations: 16, contextInputLimit: 100000, idleTimeoutSec: 180, loopThreshold: 3, researchBudget: 32, maxDelegationDepth: 2, maxParallelSubTasks: 3, subAgentTimeoutMinutes: 10, perUserRuns: 2, globalRuns: 8, backgroundTokenBudget: 2000000 }
const labels = { maxIterations: '最大工具迭代数', contextInputLimit: '上下文输入上限(tokens)', idleTimeoutSec: '单请求空转超时(秒)', loopThreshold: '死循环阈值(0 关闭)', researchBudget: '检索动作预算(0 关闭)', maxDelegationDepth: '最大委派深度', maxParallelSubTasks: '并行子任务数', subAgentTimeoutMinutes: '子 Agent 时限(分钟)', perUserRuns: '单用户同时运行任务上限', globalRuns: '全局同时运行任务上限（所有用户排队共用）', backgroundTokenBudget: '无人值守 token 预算' }
const PROVIDERS = [
  { v: 'free', l: '免费通道（内置，无需 Key）' },
  { v: 'tavily', l: 'Tavily' },
  { v: 'serpapi', l: 'SerpAPI' },
  { v: 'searxng', l: 'SearXNG（自建）' },
]

async function loadSys() {
  const [sy, st] = await Promise.all([get('/admin/system'), get('/admin/storage').catch(() => null)])
  sys.value = sy
  storage.value = st
}
async function loadStorage() {
  storage.value = await get('/admin/storage')
}
async function loadRuns() { runs.value = await get('/admin/runs') }
async function loadUsage() { usage.value = await get('/admin/usage') }
async function loadAudit() { audit.value = await get('/admin/audit') }
async function loadSettings() {
  const r = await get('/admin/settings'); s.value = r.settings
  Object.assign(search, {
    provider: r.search.provider, baseUrl: r.search.baseUrl, keys: '',
    searchDepth: r.search.searchDepth || 'basic', includeAnswer: !!r.search.includeAnswer,
    includeRawContent: !!r.search.includeRawContent, maxResults: r.search.maxResults || 10,
    keyCycleLimit: r.search.keyCycleLimit || 100, researchLibrary: !!r.search.researchLibrary,
  })
  s.value._keyMasks = r.search.keyMasks
}
const providerList = computed(() => search.provider.split(',').map((x) => x.trim()).filter(Boolean))
function toggleProvider(v) {
  const cur = providerList.value
  const next = cur.includes(v) ? cur.filter((x) => x !== v) : [...cur, v]
  search.provider = next.length ? next.join(',') : 'none'
}
const needsKey = computed(() => providerList.value.some((p) => p === 'tavily' || p === 'serpapi'))
const needsBase = computed(() => providerList.value.includes('searxng'))
async function saveSettings() {
  err.value = ''
  const { _keyMasks, ...settings } = s.value
  try {
    await put('/admin/settings', {
      settings,
      search: {
        provider: search.provider, baseUrl: search.baseUrl,
        apiKeys: search.keys.trim() ? search.keys.split('\n').map((x) => x.trim()).filter(Boolean) : null,
        searchDepth: search.searchDepth, includeAnswer: search.includeAnswer, includeRawContent: search.includeRawContent,
        maxResults: search.maxResults, keyCycleLimit: search.keyCycleLimit, researchLibrary: search.researchLibrary,
      }
    })
    auth.notify('已保存'); loadSettings()
  } catch (e) { err.value = e.message }
}
async function cancel(r) { await post(`/admin/runs/${r.id}/cancel`); setTimeout(loadRuns, 800) }
async function backup() { const r = await post('/admin/backup'); auth.notify('备份完成：' + r.dir); loadSys() }

async function openDataPicker() {
  pickerErr.value = ''
  switchStatus.value = ''
  pickerForm.newFolderName = ''
  pickerForm.copyCurrent = true
  pickerForm.restartNow = true
  const cur = storage.value?.dataDir || sys.value?.dataDir || ''
  pickerForm.targetDir = cur
  pickerOpen.value = true
  await browseTo(cur || '')
}

async function browseTo(path) {
  pickerLoading.value = true
  pickerErr.value = ''
  try {
    const q = path ? '?path=' + encodeURIComponent(path) : ''
    const res = await get('/admin/storage/browse' + q)
    browseState.value = res
    if (res.path) pickerForm.targetDir = res.path
  } catch (e) {
    pickerErr.value = e.message
    if (path) {
      try { browseState.value = await get('/admin/storage/browse') } catch { }
    }
  } finally {
    pickerLoading.value = false
  }
}

async function createSubFolder() {
  const name = pickerForm.newFolderName.trim()
  if (!name) return
  pickerErr.value = ''
  const base = (browseState.value.path || pickerForm.targetDir || '').replace(/[\\/]+$/, '')
  if (!base) { pickerErr.value = '请先选择一个盘符或上级目录'; return }
  const sep = base.includes('\\') ? '\\' : '/'
  const full = base + sep + name
  try {
    const res = await post('/admin/storage/mkdir', { path: full })
    browseState.value = res
    pickerForm.targetDir = res.path
    pickerForm.newFolderName = ''
    auth.notify('已创建文件夹：' + res.path)
  } catch (e) {
    pickerErr.value = e.message
  }
}

async function waitServiceReady() {
  for (let i = 0; i < 45; i++) {
    await new Promise((r) => setTimeout(r, 1200))
    try {
      const resp = await fetch('/healthz', { cache: 'no-store' })
      if (resp.ok) return true
    } catch { }
  }
  return false
}

async function applyDataDir() {
  const target = pickerForm.targetDir.trim()
  if (!target) { pickerErr.value = '请选择或填写目标数据目录'; return }
  pickerErr.value = ''
  switching.value = true
  switchStatus.value = pickerForm.copyCurrent ? '正在执行在线一致性备份并复制数据文件…' : '正在更新数据目录配置…'
  try {
    const res = await post('/admin/storage/data-dir', {
      dataDir: target,
      copyCurrent: pickerForm.copyCurrent,
      restartNow: pickerForm.restartNow,
    })
    if (res.restarting) {
      switchStatus.value = '数据目录配置已写入，正在平滑重启服务以挂载新目录…'
      await new Promise((r) => setTimeout(r, 1500))
      const ok = await waitServiceReady()
      pickerOpen.value = false
      if (ok) {
        auth.notify('数据目录已切换并生效：' + res.dataDir)
        await loadSys()
      } else {
        auth.notify('服务正在重启中，请稍后刷新页面确认连接')
      }
    } else {
      pickerOpen.value = false
      auth.notify(res.requiresRestart ? '配置已保存，重启服务后生效' : '数据目录已是当前目录')
      await loadSys()
    }
  } catch (e) {
    pickerErr.value = e.message
  } finally {
    switching.value = false
    switchStatus.value = ''
  }
}

function sel(t) { tab.value = t; ({ overview: loadSys, storage: loadStorage, runs: loadRuns, usage: loadUsage, audit: loadAudit, settings: loadSettings })[t]() }
onMounted(loadSys)
const sc = { succeeded: 'ok', partial: 'warn', failed: 'bad', cancelled: 'warn', interrupted: 'warn', running: 'ok', queued: 'warn' }
</script>

<template>
  <div style="padding:16px;max-width:1100px;margin:0 auto" class="col">
    <h2 style="margin:0">系统</h2>
    <nav class="tabs"><button v-for="[k, l] in [['overview', '概览'], ['storage', '存储与数据目录'], ['runs', '运行监控'], ['settings', 'Harness 与系统参数'], ['usage', '用量'], ['audit', '审计']]" :key="k" :class="{ on: tab === k }" @click="sel(k)">{{ l }}</button></nav>

    <div v-if="tab === 'overview' && sys" class="col">
      <div class="grid">
        <div class="card">程序版本<h3 style="margin:0">{{ sys.version.app }}</h3><div class="small muted">运行 {{ Math.round(sys.uptimeSeconds / 3600) }} 小时</div></div>
        <div class="card">内存<h3 style="margin:0">{{ sys.memoryMb }} MB</h3></div>
        <div class="card">数据盘剩余<h3 style="margin:0">{{ sys.diskFreeGb }} / {{ sys.diskTotalGb }} GB</h3></div>
        <div class="card">运行中任务<h3 style="margin:0">{{ sys.runningRuns }} / {{ sys.globalRunLimit }}</h3><div class="small muted">全局同时运行上限</div><span v-if="sys.draining" class="tag warn">排空中</span></div>
        <div class="card">排队中任务<h3 style="margin:0">{{ sys.queuedRuns }}</h3><div class="small muted">单用户上限 {{ sys.perUserRunLimit }}；超出的任务按提交顺序等待</div></div>
        <div class="card">账号 / Agent / 模型<h3 style="margin:0">{{ sys.users }} / {{ sys.agents }} / {{ sys.models }}</h3></div>
        <div class="card">PDF 与 OCR 扩展<h3 style="margin:0" :class="sys.addons.renderer ? '' : 'muted'">PDF {{ sys.addons.renderer ? '可用' : '未装' }} · OCR {{ sys.addons.ocr ? '可用' : '未装' }}</h3><div class="small muted">{{ sys.addons.rendererSource || '未安装时 PDF 降级为 HTML' }}</div></div>
      </div>
      <div class="card col">
        <div class="row wrap">
          <strong>部署与数据目录</strong>
          <span class="muted small">{{ sys.os }}</span>
        </div>
        <div class="small muted">部署包目录：<code>{{ sys.deploymentRoot || '—' }}</code></div>
        <div class="small">当前数据文件夹：<code>{{ sys.dataDir }}</code></div>
        <div class="small muted">最近备份：{{ (sys.backups || []).join('、') || '无' }}</div>
        <div class="row wrap">
          <button class="primary" @click="openDataPicker">选择 / 迁移数据文件夹</button>
          <button @click="backup">立即备份</button>
          <span class="muted small">也可在服务器桌面运行 YGServer.exe 可视化管理端执行启停、升级、回退与全量管理</span>
        </div>
      </div>
    </div>

    <div v-else-if="tab === 'storage'" class="col">
      <div v-if="storage" class="card col">
        <div class="row wrap">
          <strong>商业化目录架构（部署与数据分离）</strong>
          <button class="primary right" @click="openDataPicker">选择 / 切换数据文件夹</button>
        </div>
        <div class="muted small">程序升级仅替换部署包目录（app / web / resources），所有账号、模型配置、Agent、项目资料、日志与快照均独立保存在数据文件夹中。</div>
        <table>
          <tbody>
            <tr><td style="width:160px" class="muted">部署包目录</td><td><code>{{ storage.deploymentRoot }}</code></td></tr>
            <tr><td class="muted">引导配置文件</td><td><code>{{ storage.configFile }}</code></td></tr>
            <tr><td class="muted">当前数据文件夹</td><td><code><b>{{ storage.dataDir }}</b></code> <span v-if="storage.hasSystemDb" class="tag ok">正常挂载</span></td></tr>
            <tr><td class="muted">默认数据文件夹</td><td><code>{{ storage.defaultDataDir }}</code></td></tr>
            <tr><td class="muted">日志与备份目录</td><td class="small">日志：<code>{{ storage.logsDir }}</code> · 备份：<code>{{ storage.backupDir }}</code></td></tr>
            <tr><td class="muted">活跃数据体积</td><td>{{ fmtSize(storage.dataUsedBytes || 0) }}（所在磁盘可用 {{ storage.diskFreeGb }} / {{ storage.diskTotalGb }} GB）</td></tr>
          </tbody>
        </table>
      </div>
      <div v-if="storage?.drives?.length" class="card col">
        <strong>服务器磁盘卷</strong>
        <div class="grid">
          <div v-for="d in storage.drives" :key="d.root" class="card">
            <strong>{{ d.root }}</strong> <span class="muted small">{{ d.label || '本地磁盘' }}</span>
            <div class="small" style="margin-top:4px">可用 <b>{{ d.freeGb }} GB</b> / 共 {{ d.totalGb }} GB</div>
          </div>
        </div>
      </div>
    </div>

    <div v-else-if="tab === 'runs'" class="card" style="overflow:auto"><div class="muted small">仅显示运行元数据，管理员不能查看用户对话与资料正文。</div>
      <table><thead><tr><th>用户</th><th>Agent</th><th>状态</th><th>队列</th><th>验收</th><th>开始</th><th>用量</th><th></th></tr></thead><tbody>
        <tr v-for="r in runs" :key="r.id"><td>{{ r.user }}</td><td>{{ r.agent }} v{{ r.agentVersion }}</td><td><span class="tag" :class="sc[r.status]">{{ r.status }}</span> <span class="small muted">{{ r.errorClass }}</span></td><td class="small">{{ r.queuePosition ? '#' + r.queuePosition : '—' }}</td><td class="small"><span v-if="r.acceptanceStatus && r.acceptanceStatus !== 'not_requested'" class="tag" :class="r.acceptanceStatus === 'passed' ? 'ok' : r.acceptanceStatus === 'failed' ? 'bad' : 'warn'">{{ { passed: '通过', failed: '未通过', pending: '待验收', unknown: '待核对', blocked: '资料不足' }[r.acceptanceStatus] || r.acceptanceStatus }}</span><span v-else class="muted">—</span></td><td class="small">{{ fmtTime(r.startedAt) }}</td><td class="small">{{ r.inputTokens }}/{{ r.outputTokens }}</td><td><button v-if="r.live" class="link danger" @click="cancel(r)">强制取消</button></td></tr></tbody></table></div>

    <div v-else-if="tab === 'settings' && s" class="col">
      <div class="card col"><strong>Harness 默认参数</strong><div class="muted small">每项括号内是瑶光基线默认值；Agent 页里可按 Agent 单独覆盖。「全局同时运行任务上限」由所有用户共用，超过上限的任务进入跨用户 FIFO 队列；「单用户上限」仍按用户独立计数。</div>
        <div class="grid"><label v-for="(l, k) in labels" :key="k" class="f"><span>{{ l }}（默认 {{ BASE[k] }}）</span><input v-model.number="s[k]" type="number" /></label></div>
        <div class="row wrap"><label><input v-model="s.convergenceEnforced" type="checkbox" style="width:auto" /> 检索收敛强制收尾</label><label><input v-model="s.breakerEnabled" type="checkbox" style="width:auto" /> 确定性断流熔断</label><label><input v-model="s.showReasoning" type="checkbox" style="width:auto" /> 向用户展示思考内容</label><label><input v-model="s.sharedProjectsEnabled" type="checkbox" style="width:auto" /> 启用共享项目（团队协作）</label></div>
        <div class="muted small">共享项目默认关闭。开启后管理员在「团队」页建团队名册，团队长即可选人建共享项目；关闭时相关接口一律返回「功能未启用」，个人项目不受影响。</div>
        <button style="align-self:flex-start" @click="Object.assign(s, BASE, { convergenceEnforced: true, breakerEnabled: true })">全部恢复默认</button></div>
      <div class="card col"><strong>搜索服务</strong>
        <div class="muted small">可多选，按顺序构成降级链：前一通道失败（401/403/429/超时）时自动切到下一通道。免费通道无需 Key，随时可用。</div>
        <div class="row wrap">
          <label v-for="p in PROVIDERS" :key="p.v" class="row" style="gap:4px">
            <input type="checkbox" :checked="providerList.includes(p.v)" style="width:auto" @change="toggleProvider(p.v)" /> <span>{{ p.l }}</span>
          </label>
        </div>
        <div class="row"><label v-if="needsBase" class="f grow"><span>SearXNG 地址</span><input v-model="search.baseUrl" placeholder="https://searx.example.com" /></label></div>
        <label v-if="needsKey" class="f"><span>API Key（每行一个；留空不修改。当前：{{ s._keyMasks?.join('、') || '无' }}）</span><textarea v-model="search.keys" rows="3"></textarea></label>
        <div class="row wrap">
          <label class="f"><span>单次返回条数</span><input v-model.number="search.maxResults" type="number" min="1" max="20" /></label>
          <label class="f"><span>单 Key 循环上限</span><input v-model.number="search.keyCycleLimit" type="number" min="1" /></label>
          <label class="f" v-if="providerList.includes('tavily')"><span>Tavily 检索深度</span><select v-model="search.searchDepth"><option value="basic">basic</option><option value="advanced">advanced</option></select></label>
        </div>
        <div class="row wrap">
          <label><input v-model="search.includeAnswer" type="checkbox" style="width:auto" /> 附带 Tavily AI 摘要（默认关：它会改写数字与实体名）</label>
          <label><input v-model="search.includeRawContent" type="checkbox" style="width:auto" /> 返回原文（进索引，不进上下文）</label>
          <label><input v-model="search.researchLibrary" type="checkbox" style="width:auto" /> 沉淀进跨会话研究库</label>
        </div>
        <div class="muted small">当前降级链：{{ providerList.join(' → ') || '（未配置，将使用免费通道）' }}</div>
      </div>
      <div class="card col"><strong>配额</strong><div class="row"><label class="f grow"><span>单文件上限 (MB)</span><input :value="Math.round(s.maxFileBytes / 1048576)" type="number" @input="s.maxFileBytes = $event.target.value * 1048576" /></label>
        <label class="f grow"><span>每用户默认磁盘配额 (GB)</span><input :value="Math.round(s.defaultQuotaBytes / 1073741824)" type="number" @input="s.defaultQuotaBytes = $event.target.value * 1073741824" /></label></div></div>
      <div v-if="err" class="err">{{ err }}</div><button class="primary" style="align-self:flex-start" @click="saveSettings">保存</button>
    </div>

    <div v-else-if="tab === 'usage' && usage" class="grid">
      <div class="card"><strong>按模型</strong><table><tbody><tr v-for="x in usage.byModel" :key="x.model"><td>{{ x.model }}</td><td>{{ x.input }}/{{ x.output }}</td><td>{{ x.runs }} 次</td></tr></tbody></table></div>
      <div class="card"><strong>按用户</strong><table><tbody><tr v-for="x in usage.byUser" :key="x.user"><td>{{ x.user }}</td><td>{{ x.input }}/{{ x.output }}</td><td>{{ x.runs }} 次</td></tr></tbody></table></div>
      <div class="card"><strong>近 30 天</strong><table><tbody><tr v-for="x in usage.daily" :key="x.date"><td>{{ x.date }}</td><td>{{ x.input }}/{{ x.output }}</td><td>{{ x.runs }} 次</td></tr></tbody></table></div>
    </div>

    <div v-else-if="tab === 'audit'" class="card" style="overflow:auto"><table><tbody><tr v-for="(a, i) in audit" :key="i"><td class="small muted" style="white-space:nowrap">{{ fmtTime(a.at) }}</td><td>{{ a.actor }}</td><td>{{ a.action }}</td><td>{{ a.target }}</td><td class="small muted">{{ a.detail }}</td></tr></tbody></table></div>

    <!-- 数据文件夹可视化选择与迁移弹窗 -->
    <div v-if="pickerOpen" class="modal-bg" @click.self="!switching && (pickerOpen = false)">
      <div class="modal col" style="width:min(760px,95vw)">
        <h3 style="margin:0">选择或迁移数据文件夹</h3>
        <div class="muted small">选择服务器上的任意独立文件夹存放数据库、用户资料、密钥、日志与备份。不能放在磁盘根目录或部署包/源码目录内。</div>

        <div class="row wrap" v-if="browseState.drives?.length">
          <span class="small muted">磁盘卷：</span>
          <button v-for="d in browseState.drives" :key="d.root" type="button" @click="browseTo(d.root)">
            {{ d.root }}（余 {{ d.freeGb }}G）
          </button>
          <button v-if="browseState.parent !== null && browseState.path" type="button" @click="browseTo(browseState.parent || '')">⬆ 上一级</button>
        </div>

        <div class="row">
          <label class="f grow">
            <span>目标数据目录路径</span>
            <input v-model="pickerForm.targetDir" placeholder="如 D:\YGserver\data 或 E:\YGData" @keydown.enter.prevent="browseTo(pickerForm.targetDir)" />
          </label>
          <button type="button" style="align-self:flex-end" @click="browseTo(pickerForm.targetDir)">浏览该路径</button>
        </div>

        <div class="card col" style="max-height:240px;overflow:auto;padding:10px">
          <div class="row wrap small">
            <span>当前浏览：<code>{{ browseState.path || '（磁盘列表）' }}</code></span>
            <span v-if="browseState.isCurrent" class="tag ok">当前使用中</span>
            <span v-else-if="browseState.hasSystemDb" class="tag ok">含已有 YGServer 数据库</span>
            <span v-if="browseState.validationError && browseState.path" class="tag warn">{{ browseState.validationError }}</span>
          </div>
          <div v-if="pickerLoading" class="muted small">正在读取目录…</div>
          <table v-else>
            <tbody>
              <tr v-for="dir in browseState.directories" :key="dir.path" style="cursor:pointer" @click="browseTo(dir.path)">
                <td>📁 <b>{{ dir.name }}</b></td>
                <td class="small">
                  <span v-if="dir.hasSystemDb" class="tag ok">含已有数据库</span>
                  <span v-else-if="!dir.selectable" class="muted">{{ dir.validationError }}</span>
                </td>
                <td style="text-align:right"><button type="button" class="link" @click.stop="pickerForm.targetDir = dir.path">选定</button></td>
              </tr>
              <tr v-if="!browseState.directories?.length"><td colspan="3" class="muted small">当前文件夹下暂无子目录，可直接选定当前路径或在下方新建子文件夹。</td></tr>
            </tbody>
          </table>
        </div>

        <div class="row" v-if="browseState.path">
          <input v-model="pickerForm.newFolderName" class="grow" placeholder="在当前目录下新建子文件夹名称（如 YGData）" @keydown.enter.prevent="createSubFolder" />
          <button type="button" @click="createSubFolder">+ 新建文件夹</button>
        </div>

        <div class="card col" style="gap:8px">
          <strong>切换方式</strong>
          <label class="row" style="gap:6px">
            <input v-model="pickerForm.copyCurrent" :value="true" type="radio" style="width:auto" />
            <span><b>复制当前全部数据并切换（推荐）</b> — 在线快照复制所有数据库、资料与证书到新目录，原目录保留作备份</span>
          </label>
          <label class="row" style="gap:6px">
            <input v-model="pickerForm.copyCurrent" :value="false" type="radio" style="width:auto" />
            <span><b>直接挂载目标目录</b> — 不复制当前数据，直接使用目标目录内已有数据库（若为空则初始化新系统库）</span>
          </label>
          <label class="row" style="gap:6px;margin-top:4px">
            <input v-model="pickerForm.restartNow" type="checkbox" style="width:auto" />
            <span>保存后自动平滑重启服务使新数据目录立即生效</span>
          </label>
        </div>

        <div v-if="switchStatus" class="card small">{{ switchStatus }}</div>
        <div v-if="pickerErr" class="err">{{ pickerErr }}</div>

        <div class="row">
          <button class="primary" :disabled="switching" @click="applyDataDir">{{ switching ? '正在切换…' : '确认切换数据目录' }}</button>
          <button type="button" :disabled="switching" @click="pickerOpen = false">取消</button>
        </div>
      </div>
    </div>
  </div>
</template>
