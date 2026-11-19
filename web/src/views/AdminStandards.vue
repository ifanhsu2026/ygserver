<script setup>
import { ref, reactive, computed, onMounted, watch } from 'vue'
import { get, put } from '../api'
import { md } from '../md'
import { useAuth } from '../store'

const auth = useAuth()
// 前缀 → 子库名
const PREFIX = { N: '内容', X: '表达', F: '格式', E: '证据', D: '交付' }
const rank = (p) => { const i = Object.keys(PREFIX).indexOf(p); return i < 0 ? 99 : i }

const ov = ref(null); const ovErr = ref(''); const list = ref([]); const loading = ref(true); const err = ref('')
const prefix = ref(''); const q = ref('')
const sublibs = ref([]); const sub = ref(''); const subBody = ref(null); const subErr = ref('')
const bodies = ref({}); const openId = ref('')
const show = ref(false); const editing = ref(null); const saving = ref(false); const bodyLoading = ref(false)
const f = reactive({ name: '', applies: '', summary: '', body: '' })

const counts = computed(() => {
  const c = { ...(ov.value?.standardsByPrefix || {}) }
  for (const s of list.value) if (s.prefix && c[s.prefix] == null) c[s.prefix] = 0
  return c
})
const prefixes = computed(() => Object.keys(counts.value).sort((a, b) => rank(a) - rank(b)))
const total = computed(() => ov.value?.standardCount ?? list.value.length)
const groups = computed(() => {
  const m = {}
  for (const s of list.value) { const p = s.prefix || (s.id || '').slice(0, 1); (m[p] ||= []).push(s) }
  return Object.keys(m).sort((a, b) => rank(a) - rank(b)).map(p => ({ prefix: p, items: m[p] }))
})
const curSub = computed(() => sublibs.value.find(x => x.prefix === sub.value) || null)

async function loadOverview() {
  ovErr.value = ''
  try { ov.value = await get('/admin/resources/overview') } catch (e) { ovErr.value = '总览加载失败：' + e.message }
}
async function loadList() {
  loading.value = true; err.value = ''
  const p = []
  if (prefix.value) p.push('prefix=' + encodeURIComponent(prefix.value))
  if (q.value.trim()) p.push('q=' + encodeURIComponent(q.value.trim()))
  try { list.value = await get('/admin/resources/standards' + (p.length ? '?' + p.join('&') : '')) }
  catch (e) { err.value = e.message; list.value = [] }
  finally { loading.value = false }
}
async function loadSubs() {
  subErr.value = ''
  try {
    sublibs.value = await get('/admin/resources/sublibraries')
    if (!sub.value && sublibs.value.length) selectSub(sublibs.value[0].prefix)
  } catch (e) { subErr.value = e.message; sublibs.value = [] }
}
async function selectSub(p) {
  sub.value = p; subBody.value = null; subErr.value = ''
  try { subBody.value = await get('/admin/resources/sublibraries/' + encodeURIComponent(p)) }
  catch (e) { subErr.value = e.message }
}
function setPrefix(p) { prefix.value = p; loadList() }
async function toggleBody(s) {
  if (openId.value === s.id) { openId.value = ''; return }
  openId.value = s.id
  if (bodies.value[s.id] === undefined) {
    try { const d = await get('/admin/resources/standards/' + encodeURIComponent(s.id)); bodies.value[s.id] = d.body || '' }
    catch (e) { bodies.value[s.id] = ''; auth.notify(e.message) }
  }
}
async function openEdit(s) {
  editing.value = s; err.value = ''; show.value = true; bodyLoading.value = true
  Object.assign(f, { name: s.name, applies: s.applies, summary: s.summary, body: '' })
  try { const d = await get('/admin/resources/standards/' + encodeURIComponent(s.id)); f.body = d.body || '' }
  catch (e) { err.value = e.message }
  finally { bodyLoading.value = false }
}
async function save() {
  err.value = ''; saving.value = true
  try {
    await put('/admin/resources/standards/' + encodeURIComponent(editing.value.id), { name: f.name, applies: f.applies, summary: f.summary, body: f.body })
    show.value = false; auth.notify('已保存')
    bodies.value = {}; openId.value = ''
    await loadList(); await loadOverview()
  } catch (e) { err.value = e.message } finally { saving.value = false }
}
let timer = null
watch(q, () => { clearTimeout(timer); timer = setTimeout(loadList, 300) })
onMounted(() => { loadOverview(); loadList(); loadSubs() })
</script>

<template>
  <div style="padding:16px;max-width:1200px;margin:0 auto" class="col">
    <div class="row wrap"><h2 style="margin:0">规范库</h2><span class="muted small">规范定义「交付物长什么样」，机器校验项直接决定验收是否通过。</span></div>

    <div class="card col">
      <div class="row wrap"><strong>共 {{ total }} 条规范</strong>
        <span v-for="p in prefixes" :key="p" class="tag">{{ PREFIX[p] || p }} {{ counts[p] }}</span></div>
      <div v-if="ovErr" class="err small">{{ ovErr }}</div>
    </div>

    <div class="card col">
      <strong>子库</strong>
      <nav class="tabs"><button v-for="s in sublibs" :key="s.prefix" :class="{ on: sub === s.prefix }" @click="selectSub(s.prefix)">{{ s.name || s.prefix }}（{{ s.prefix }}）</button></nav>
      <div v-if="subErr" class="err small">{{ subErr }}</div>
      <div v-else-if="curSub" class="col">
        <div class="row wrap"><span class="tag">{{ curSub.prefix }}</span><strong>{{ curSub.name }}</strong>
          <span class="muted small">面向用户的提问：{{ curSub.query || '（未填写）' }}</span></div>
        <div v-if="subBody" class="card md" v-html="md(subBody.body || '')"></div>
        <div v-else class="muted small">子库正文加载中…</div>
      </div>
      <div v-else-if="!sublibs.length" class="muted small">暂无子库。</div>
    </div>

    <div class="card col">
      <nav class="tabs"><button :class="{ on: prefix === '' }" @click="setPrefix('')">全部</button>
        <button v-for="p in prefixes" :key="p" :class="{ on: prefix === p }" @click="setPrefix(p)">{{ PREFIX[p] || p }}（{{ counts[p] }}）</button></nav>
      <div class="row wrap"><input v-model="q" class="grow" placeholder="按名称、适用范围或摘要搜索" />
        <span class="muted small">机器校验项由正文「## 机器校验项」段落解析而来，只读。</span></div>
    </div>

    <div v-if="err" class="err">{{ err }} <button class="link" @click="loadList">重试</button></div>

    <div class="col">
      <div v-if="loading" class="card muted">加载中…</div>
      <div v-else-if="!list.length" class="card muted">没有匹配的规范。</div>
      <details v-for="g in groups" :key="g.prefix" class="card"><summary><strong>{{ PREFIX[g.prefix] || g.prefix }}</strong>（{{ g.prefix }}，{{ g.items.length }} 条）</summary>
        <div style="overflow:auto"><table><thead><tr><th>编号</th><th>名称</th><th>适用范围</th><th>摘要</th><th>机器校验项</th><th></th></tr></thead><tbody>
          <template v-for="s in g.items" :key="s.id">
            <tr><td>{{ s.id }}</td><td>{{ s.name }}</td><td class="small">{{ s.applies }}</td>
              <td class="small muted">{{ s.summary }}</td>
              <td class="small"><code v-for="c in s.checks" :key="c.key" style="display:block">{{ c.key }} = {{ c.value }}</code>
                <span v-if="!s.checks?.length" class="muted">—</span>
                <div v-if="s.templates?.length" class="muted">模板：{{ s.templates.join('、') }}</div></td>
              <td style="white-space:nowrap"><button class="link" @click="toggleBody(s)">{{ openId === s.id ? '收起' : '查看正文' }}</button><button class="link" @click="openEdit(s)">编辑</button></td></tr>
            <tr v-if="openId === s.id"><td colspan="6"><div class="card md" v-html="md(bodies[s.id] || '')"></div></td></tr>
          </template>
        </tbody></table></div>
      </details>
    </div>

    <div v-if="show" class="modal-bg" @click.self="show = false"><form class="modal col" @submit.prevent="save">
      <h3 style="margin:0">编辑规范 {{ editing?.id }}</h3>
      <label class="f"><span>名称</span><input v-model="f.name" required /></label>
      <label class="f"><span>适用范围（逗号分隔）</span><input v-model="f.applies" /></label>
      <label class="f"><span>摘要</span><textarea v-model="f.summary" rows="3"></textarea></label>
      <label class="f"><span>正文（Markdown）</span><textarea v-model="f.body" rows="18"></textarea></label>
      <div class="muted small">机器校验项写在正文的「## 机器校验项」段落里，改这里即改验收标准；保存后自动重新解析。</div>
      <div v-if="bodyLoading" class="muted small">正文加载中…</div>
      <div v-if="err" class="err">{{ err }}</div>
      <div class="row"><button class="primary" :disabled="saving">{{ saving ? '保存中…' : '保存' }}</button><button type="button" @click="show = false">取消</button></div>
    </form></div>
  </div>
</template>
