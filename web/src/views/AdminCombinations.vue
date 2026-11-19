<script setup>
import { ref, reactive, computed, onMounted, watch } from 'vue'
import { get, put } from '../api'
import { useAuth } from '../store'

const auth = useAuth()
const list = ref([]); const loading = ref(true); const err = ref(''); const q = ref('')
const skills = ref([]); const standards = ref([]); const candErr = ref('')
const bodies = ref({}); const openCode = ref('')
const show = ref(false); const editing = ref(null); const saving = ref(false)
const f = reactive({ name: '', scene: '', triggers: '', methods: [], standards: [] })

const splitList = (s) => (s || '').split(/[,，]/).map(x => x.trim()).filter(Boolean)
// 已选项排在最前：多选框的取值顺序就是保存顺序，方法序列的先后有意义。
function ordered(selected, pool) {
  const ids = selected || []
  const chosen = ids.map(id => {
    const hit = pool.find(x => x.id === id)
    return { id, label: hit ? `${hit.id} ${hit.name}` : `${id}（不存在）` }
  })
  const rest = pool.filter(x => !ids.includes(x.id)).map(x => ({ id: x.id, label: `${x.id} ${x.name}` }))
  return [...chosen, ...rest]
}
const methodOptions = computed(() => ordered(f.methods, skills.value))
const standardOptions = computed(() => ordered(f.standards, standards.value))

async function loadList() {
  loading.value = true; err.value = ''
  const p = q.value.trim() ? '?q=' + encodeURIComponent(q.value.trim()) : ''
  try { list.value = await get('/admin/resources/combinations' + p) }
  catch (e) { err.value = e.message; list.value = [] }
  finally { loading.value = false }
}
async function loadCandidates() {
  candErr.value = ''
  try {
    const [sk, st] = await Promise.all([get('/admin/resources/skills'), get('/admin/resources/standards')])
    skills.value = sk || []; standards.value = st || []
  } catch (e) { candErr.value = '候选列表加载失败，方法与规范无法多选：' + e.message }
}
async function toggleText(x) {
  if (openCode.value === x.code) { openCode.value = ''; return }
  openCode.value = x.code
  if (bodies.value[x.code] === undefined) {
    try { const d = await get('/admin/resources/combinations/' + encodeURIComponent(x.code)); bodies.value[x.code] = d.text || '' }
    catch (e) { bodies.value[x.code] = ''; auth.notify(e.message) }
  }
}
function openEdit(x) {
  editing.value = x; err.value = ''
  Object.assign(f, { name: x.name, scene: x.scene, triggers: (x.triggers || []).join('，'), methods: [...(x.methods || [])], standards: [...(x.standards || [])] })
  show.value = true
}
async function save() {
  err.value = ''; saving.value = true
  try {
    await put('/admin/resources/combinations/' + encodeURIComponent(editing.value.code), {
      name: f.name, scene: f.scene, triggers: splitList(f.triggers), methods: [...f.methods], standards: [...f.standards]
    })
    show.value = false; auth.notify('已保存'); bodies.value = {}; openCode.value = ''; await loadList()
  } catch (e) { err.value = e.message } finally { saving.value = false }
}
let timer = null
watch(q, () => { clearTimeout(timer); timer = setTimeout(loadList, 300) })
onMounted(() => { loadList(); loadCandidates() })
</script>

<template>
  <div style="padding:16px;max-width:1200px;margin:0 auto" class="col">
    <div class="row wrap"><h2 style="margin:0">组合库</h2>
      <span class="muted small">组合把「触发词 → 方法序列 → 适用规范」固定下来，供 Agent 直接引用。</span></div>

    <div class="card col">
      <div class="row wrap"><input v-model="q" class="grow" placeholder="按名称、场景或触发词搜索" />
        <span class="muted small">共 {{ list.length }} 条组合</span></div>
      <div v-if="candErr" class="err small">{{ candErr }}</div>
    </div>

    <div v-if="err" class="err">{{ err }} <button class="link" @click="loadList">重试</button></div>

    <div class="card" style="overflow:auto"><table><thead><tr><th>编号</th><th>名称</th><th>场景</th><th>触发词</th><th>方法序列</th><th>适用规范</th><th></th></tr></thead><tbody>
      <tr v-if="loading"><td colspan="7" class="muted">加载中…</td></tr>
      <tr v-else-if="!list.length"><td colspan="7" class="muted">没有匹配的组合。</td></tr>
      <template v-for="x in list" :key="x.code">
        <tr><td>{{ x.code }}</td><td>{{ x.name }}</td><td class="small">{{ x.scene }}</td>
          <td class="small">{{ (x.triggers || []).join('、') }}</td>
          <td class="small">{{ (x.methods || []).join(' → ') }}</td>
          <td class="small">{{ (x.standards || []).join('、') }}</td>
          <td style="white-space:nowrap"><button class="link" @click="toggleText(x)">{{ openCode === x.code ? '收起' : '查看' }}</button><button class="link" @click="openEdit(x)">编辑</button></td></tr>
        <tr v-if="openCode === x.code"><td colspan="7"><pre style="white-space:pre-wrap" class="small">{{ bodies[x.code] || '' }}</pre></td></tr>
      </template>
    </tbody></table></div>

    <div v-if="show" class="modal-bg" @click.self="show = false"><form class="modal col" @submit.prevent="save">
      <h3 style="margin:0">编辑组合 {{ editing?.code }}</h3>
      <label class="f"><span>名称</span><input v-model="f.name" required /></label>
      <label class="f"><span>场景</span><input v-model="f.scene" /></label>
      <label class="f"><span>触发词（逗号分隔）</span><input v-model="f.triggers" /></label>
      <label class="f"><span>方法序列（多选，已选项排在最前，取值顺序即保存顺序）</span>
        <select v-model="f.methods" multiple size="10">
          <option v-for="o in methodOptions" :key="o.id" :value="o.id">{{ o.label }}</option>
        </select></label>
      <label class="f"><span>适用规范（多选）</span>
        <select v-model="f.standards" multiple size="8">
          <option v-for="o in standardOptions" :key="o.id" :value="o.id">{{ o.label }}</option>
        </select></label>
      <div class="muted small">方法与规范只能从现有条目里选；填了不存在的编号，服务端会直接拒绝保存。</div>
      <div v-if="err" class="err">{{ err }}</div>
      <div class="row"><button class="primary" :disabled="saving">{{ saving ? '保存中…' : '保存' }}</button><button type="button" @click="show = false">取消</button></div>
    </form></div>
  </div>
</template>
