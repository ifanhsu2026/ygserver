<script setup>
import { ref, reactive, computed, onMounted } from 'vue'
import { useRoute } from 'vue-router'
import { get, post, upload, uuidv4 } from '../api'
import { useAuth } from '../store'

const auth = useAuth()
const route = useRoute()
const pid = ref(''); const proj = ref(null); const step = ref(1)
const file = ref(null); const busy = ref(false); const err = ref('')
const headers = ref([]); const unknownCols = ref([]); const missingRequired = ref(false)
const mapping = reactive({}); const mappingTouched = ref(false)
const rows = ref([]); const results = ref([])
const batchId = ref(''); const duplicateMode = ref('skip'); const lastPayload = ref(null)

const FIELDS = [
  { key: 'companyName', label: '公司名称', required: true },
  { key: 'name', label: '项目名', required: true },
  { key: 'sector', label: '赛道' },
  { key: 'round', label: '轮次' },
  { key: 'raiseAmount', label: '融资金额' },
  { key: 'valuation', label: '投前估值' },
  { key: 'amountUnit', label: '金额单位' },
  { key: 'ownerName', label: '负责人' },
  { key: 'team', label: '投资归属' },
  { key: 'oneLinerOpinion', label: '一句话观点' },
  { key: 'description', label: '描述' },
]
const OUT = { imported: '已导入', exists: '已存在', failed: '失败', skipped: '未勾选' }
const OUTCLS = { imported: 'ok', exists: 'warn', failed: 'bad', skipped: '' }

const total = computed(() => rows.value.length)
const errCount = computed(() => rows.value.filter(r => r.error).length)
const dupCount = computed(() => rows.value.filter(r => r.duplicate).length)
const selCount = computed(() => rows.value.filter(r => !r.error && r.selected).length)
const canCount = computed(() => rows.value.filter(r => !r.error).length)
const allChecked = computed(() => canCount.value > 0 && selCount.value === canCount.value)
const countOf = (o) => results.value.filter(r => r.outcome === o).length

function applyMap(m) {
  for (const f of FIELDS) mapping[f.key] = m?.[f.key] || ''
}
async function load() {
  try { proj.value = await get(`/shared-projects/${pid.value}`) } catch (e) { err.value = e.message }
}
async function onFile(e) {
  const f = e.target.files?.[0]; if (!f) return
  if (!/\.xlsx$/i.test(f.name)) { auth.notify('请选择 .xlsx 格式的台账文件'); e.target.value = ''; return }
  file.value = f; await doPreview()
}
async function doPreview() {
  if (!file.value) { auth.notify('请先选择 xlsx 文件'); return }
  busy.value = true; err.value = ''
  try {
    const fields = {}
    if (mappingTouched.value) fields.mapping = JSON.stringify(mapping)
    const r = await upload(`/shared-projects/${pid.value}/import/preview`, file.value, fields)
    headers.value = r?.map?.headers || []
    unknownCols.value = r?.map?.unknown || []
    missingRequired.value = !!r?.map?.missingRequired
    applyMap(r?.map?.mapping)
    if (r?.batchId) batchId.value = r.batchId
    // 有错、重复的行默认不勾；其余按服务端建议勾上
    rows.value = (r?.rows || []).map(x => ({ ...x, selected: x.error ? false : (x.duplicate ? false : x.selected !== false) }))
    step.value = 1
    auth.notify(`已解析 ${rows.value.length} 行`)
  } catch (e) { err.value = e.message; auth.notify(e.message) }
  finally { busy.value = false }
}
function onMappingChange() { mappingTouched.value = true }
function dupText(r) {
  if (!r.duplicate) return ''
  const d = String(r.duplicateOf || '')
  return d ? (d.length > 16 ? `与已有项目重复（${d.slice(0, 8)}）` : `与已有项目重复（${d}）`) : '与已有项目重复'
}
function toggleAll(v) { rows.value.forEach(r => { if (!r.error) r.selected = v }) }
function pickRow(r) { r.selected = !r.selected }
function buildPayload() {
  return {
    batchId: batchId.value || uuidv4(),
    template: proj.value?.template || 'venture-standard',
    stage: proj.value?.stage || 'sourcing',
    duplicateMode: duplicateMode.value,
    rows: rows.value.map(r => ({ rowNumber: r.rowNumber, companyName: r.companyName, name: r.name, values: r.values || {}, selected: !r.error && !!r.selected })),
  }
}
async function applyImport() {
  if (!selCount.value) { auth.notify('请至少勾选一行'); return }
  busy.value = true; err.value = ''
  try {
    const payload = buildPayload()
    const r = await post(`/shared-projects/${pid.value}/import/apply`, payload)
    if (r?.batchId) batchId.value = r.batchId
    lastPayload.value = payload
    results.value = r?.rows || []
    step.value = 3
  } catch (e) { err.value = e.message; auth.notify(e.message) }
  finally { busy.value = false }
}
async function rerun() {
  if (!lastPayload.value) return
  busy.value = true; err.value = ''
  try {
    const r = await post(`/shared-projects/${pid.value}/import/apply`, lastPayload.value)
    if (r?.batchId) batchId.value = r.batchId
    results.value = r?.rows || []
    auth.notify('已按同一批次重跑')
  } catch (e) { err.value = e.message; auth.notify(e.message) }
  finally { busy.value = false }
}
onMounted(() => {
  const segs = window.location.pathname.split('/').filter(Boolean)
  pid.value = route.params.id || segs[segs.length - 2] || ''
  load()
})
</script>

<template>
  <div style="padding:16px;max-width:1100px;margin:0 auto" class="col">
    <div class="row">
      <h2 style="margin:0">导入台账</h2>
      <span class="muted small">{{ proj?.name || '' }}｜从 Excel 台账批量导入项目：先确认列映射与重复，再人工勾选落库</span>
      <span style="flex:1"></span>
      <router-link to="/shared-projects" class="link">← 返回共享项目</router-link>
    </div>
    <div class="row">
      <span class="tag" :class="step === 1 ? 'ok' : ''">1 上传与列映射</span>
      <span class="tag" :class="step === 2 ? 'ok' : ''">2 预览与勾选</span>
      <span class="tag" :class="step === 3 ? 'ok' : ''">3 导入结果</span>
    </div>
    <div v-if="err" class="err">{{ err }}</div>

    <div v-if="step === 1" class="col">
      <div class="card col">
        <div class="row wrap">
          <label class="f" style="flex:1;min-width:240px"><span>Excel 台账文件（.xlsx）</span>
            <input type="file" accept=".xlsx" @change="onFile" /></label>
          <a :href="`/api/v1/shared-projects/${pid}/import/template`">下载模板</a>
        </div>
        <div class="row wrap">
          <span class="muted small">选择文件后自动解析并给出列映射建议；改完映射可按当前映射重新预览。</span>
          <span style="flex:1"></span>
          <button class="link" :disabled="!file || busy" @click="doPreview">按当前映射重新预览</button>
        </div>
      </div>

      <div v-if="headers.length" class="card col">
        <div class="row"><b>列映射</b><span class="muted small">每个项目字段选一个 Excel 表头；不导入的字段留空。</span></div>
        <div v-if="missingRequired" class="err">服务端判定缺少必需列：请确认带 * 的字段（公司名称、项目名）都已映射到表头，否则这些行无法导入。</div>
        <div v-if="unknownCols.length" class="muted small">未识别的列（不导入）：{{ unknownCols.join('、') }}</div>
        <table>
          <thead><tr><th style="width:180px">项目字段</th><th>Excel 表头</th></tr></thead>
          <tbody>
            <tr v-for="f in FIELDS" :key="f.key">
              <td>{{ f.label }}<span v-if="f.required" class="err"> *</span></td>
              <td><select v-model="mapping[f.key]" @change="onMappingChange">
                <option value="">（不导入）</option>
                <option v-for="(h, i) in headers" :key="i" :value="h">{{ h }}</option>
              </select></td>
            </tr>
          </tbody>
        </table>
        <div class="row">
          <span class="muted small">共解析 {{ total }} 行</span>
          <span style="flex:1"></span>
          <button class="primary" :disabled="busy" @click="step = 2">下一步：预览与勾选</button>
        </div>
      </div>
      <div v-if="!headers.length" class="card muted small">还没有解析文件。请先选择 xlsx 台账，或先下载模板按格式填写。</div>
    </div>

    <div v-else-if="step === 2" class="col">
      <div class="card row wrap">
        <span>共 <b>{{ total }}</b> 行</span>
        <span>可导入 <b>{{ selCount }}</b> 行</span>
        <span class="tag bad">有错 {{ errCount }} 行</span>
        <span class="tag warn">重复 {{ dupCount }} 行</span>
        <span style="flex:1"></span>
        <label class="f" style="width:auto"><span>重复行处理</span>
          <select v-model="duplicateMode"><option value="skip">跳过重复行</option><option value="import">仍按台账导入</option></select></label>
      </div>
      <div class="card" style="overflow:auto"><table>
        <thead><tr><th style="width:48px"><input type="checkbox" style="width:auto" :checked="allChecked" @change="toggleAll($event.target.checked)" /></th><th style="width:60px">行号</th><th>公司</th><th>项目</th><th>校验</th><th>说明</th></tr></thead>
        <tbody>
          <tr v-for="r in rows" :key="r.rowNumber">
            <td><input type="checkbox" style="width:auto" :disabled="!!r.error" :checked="!!r.selected" @change="pickRow(r)" /></td>
            <td>{{ r.rowNumber }}</td>
            <td>{{ r.companyName || '—' }}</td>
            <td>{{ r.name || '—' }}</td>
            <td><span v-if="r.error" class="tag bad">有误</span><span v-else-if="r.duplicate" class="tag warn">与已有项目重复</span><span v-else class="tag ok">可导入</span></td>
            <td class="small muted">{{ r.error || dupText(r) }}</td>
          </tr>
          <tr v-if="!rows.length"><td colspan="6" class="muted small">没有解析到数据行</td></tr>
        </tbody>
      </table></div>
      <div class="row">
        <button class="link" @click="step = 1">← 返回列映射</button>
        <span class="muted small">有错的行不能勾选；重复的行默认不勾，需要时可人工勾上。</span>
        <span style="flex:1"></span>
        <button class="primary" :disabled="busy || !selCount" @click="applyImport">导入勾选的 {{ selCount }} 行</button>
      </div>
    </div>

    <div v-else class="col">
      <div class="card row wrap">
        <span>共 <b>{{ results.length }}</b> 行</span>
        <span class="tag ok">已导入 {{ countOf('imported') }}</span>
        <span class="tag warn">已存在 {{ countOf('exists') }}</span>
        <span class="tag bad">失败 {{ countOf('failed') }}</span>
        <span class="tag">未勾选 {{ countOf('skipped') }}</span>
        <span style="flex:1"></span>
        <button class="link" :disabled="busy" @click="rerun">重新导入本批</button>
      </div>
      <div class="card" style="overflow:auto"><table>
        <thead><tr><th style="width:60px">行号</th><th>公司</th><th>项目</th><th>结果</th><th>说明</th><th>项目</th></tr></thead>
        <tbody>
          <tr v-for="r in results" :key="r.rowNumber">
            <td>{{ r.rowNumber }}</td>
            <td>{{ r.companyName || '—' }}</td>
            <td>{{ r.name || '—' }}</td>
            <td><span class="tag" :class="OUTCLS[r.outcome]">{{ OUT[r.outcome] || r.outcome || '—' }}</span></td>
            <td class="small muted">{{ r.message || '' }}</td>
            <td class="small"><router-link v-if="r.projectId" class="link" :to="`/projects/${r.projectId}`">{{ r.projectId.slice(0, 8) }}</router-link><span v-else class="muted">—</span></td>
          </tr>
          <tr v-if="!results.length"><td colspan="6" class="muted small">没有结果</td></tr>
        </tbody>
      </table></div>
      <div class="row">
        <span class="muted small">「重新导入本批」用同一批次号重跑，已成功的行不会重复导入。</span>
        <span style="flex:1"></span>
        <router-link to="/shared-projects" class="link">返回共享项目</router-link>
      </div>
    </div>
  </div>
</template>
