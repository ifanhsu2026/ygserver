<script setup>
import { ref, reactive, computed, onMounted, watch } from 'vue'
import { get, put } from '../api'
import { md } from '../md'
import { useAuth } from '../store'

const auth = useAuth()
// 前缀 → 子库名。overview 不返回名字，用固定映射。
const PREFIX = { G: '获取', R: '阅读', A: '分析', W: '生成', Q: '检查', B: '辅助', Z: '专业' }
const rank = (p) => { const i = Object.keys(PREFIX).indexOf(p); return i < 0 ? 99 : i }

const ov = ref(null); const ovErr = ref(''); const list = ref([]); const loading = ref(true); const err = ref('')
const prefix = ref(''); const q = ref('')
const bodies = ref({}); const openId = ref('')
const show = ref(false); const editing = ref(null); const saving = ref(false); const bodyLoading = ref(false)
const f = reactive({ name: '', category: '', io: '', summary: '', body: '' })

const counts = computed(() => {
  const c = { ...(ov.value?.skillsByPrefix || {}) }
  for (const s of list.value) if (s.prefix && c[s.prefix] == null) c[s.prefix] = 0
  return c
})
const prefixes = computed(() => Object.keys(counts.value).sort((a, b) => rank(a) - rank(b)))
const total = computed(() => ov.value?.skillCount ?? list.value.length)

async function loadOverview() {
  ovErr.value = ''
  try { ov.value = await get('/admin/resources/overview') } catch (e) { ovErr.value = '总览加载失败：' + e.message }
}
async function loadList() {
  loading.value = true; err.value = ''
  const p = []
  if (prefix.value) p.push('prefix=' + encodeURIComponent(prefix.value))
  if (q.value.trim()) p.push('q=' + encodeURIComponent(q.value.trim()))
  try { list.value = await get('/admin/resources/skills' + (p.length ? '?' + p.join('&') : '')) }
  catch (e) { err.value = e.message; list.value = [] }
  finally { loading.value = false }
}
function setPrefix(p) { prefix.value = p; loadList() }
async function toggleBody(s) {
  if (openId.value === s.id) { openId.value = ''; return }
  openId.value = s.id
  if (bodies.value[s.id] === undefined) {
    try { const d = await get('/admin/resources/skills/' + encodeURIComponent(s.id)); bodies.value[s.id] = d.body || '' }
    catch (e) { bodies.value[s.id] = ''; auth.notify(e.message) }
  }
}
async function openEdit(s) {
  editing.value = s; err.value = ''; show.value = true; bodyLoading.value = true
  Object.assign(f, { name: s.name, category: s.category, io: s.io, summary: s.summary, body: '' })
  try { const d = await get('/admin/resources/skills/' + encodeURIComponent(s.id)); f.body = d.body || '' }
  catch (e) { err.value = e.message }
  finally { bodyLoading.value = false }
}
async function save() {
  err.value = ''; saving.value = true
  try {
    await put('/admin/resources/skills/' + encodeURIComponent(editing.value.id), { name: f.name, category: f.category, io: f.io, summary: f.summary, body: f.body })
    show.value = false; auth.notify('已保存')
    bodies.value = {}; openId.value = ''
    await loadList(); await loadOverview()
  } catch (e) { err.value = e.message } finally { saving.value = false }
}
let timer = null
watch(q, () => { clearTimeout(timer); timer = setTimeout(loadList, 300) })
onMounted(() => { loadOverview(); loadList() })
</script>

<template>
  <div style="padding:16px;max-width:1200px;margin:0 auto" class="col">
    <div class="row wrap"><h2 style="margin:0">技能库</h2><span class="muted small">元方法池：Agent 绑定技能 ID 获得可复用的工作方法。</span></div>

    <div class="card col">
      <div class="row wrap"><strong>共 {{ total }} 条技能</strong>
        <span v-for="p in prefixes" :key="p" class="tag">{{ PREFIX[p] || p }} {{ counts[p] }}</span></div>
      <div v-if="ovErr" class="err small">{{ ovErr }}</div>
    </div>

    <div class="card col">
      <nav class="tabs"><button :class="{ on: prefix === '' }" @click="setPrefix('')">全部</button>
        <button v-for="p in prefixes" :key="p" :class="{ on: prefix === p }" @click="setPrefix(p)">{{ PREFIX[p] || p }}（{{ counts[p] }}）</button></nav>
      <div class="row wrap"><input v-model="q" class="grow" placeholder="按名称、分类或摘要搜索" />
        <span class="muted small">「查看」展开正文，「编辑」可改名称、分类、输入输出、摘要与正文。</span></div>
    </div>

    <div v-if="err" class="err">{{ err }} <button class="link" @click="loadList">重试</button></div>

    <div class="card" style="overflow:auto"><table><thead><tr><th>编号</th><th>名称</th><th>分类</th><th>输入输出</th><th>摘要</th><th></th></tr></thead><tbody>
      <tr v-if="loading"><td colspan="6" class="muted">加载中…</td></tr>
      <tr v-else-if="!list.length"><td colspan="6" class="muted">没有匹配的技能。</td></tr>
      <template v-for="s in list" :key="s.id">
        <tr><td>{{ s.id }}</td><td>{{ s.name }}</td><td class="small">{{ s.category }}</td>
          <td class="small">{{ s.io }}</td><td class="small muted">{{ s.summary }}</td>
          <td style="white-space:nowrap"><button class="link" @click="toggleBody(s)">{{ openId === s.id ? '收起' : '查看' }}</button><button class="link" @click="openEdit(s)">编辑</button></td></tr>
        <tr v-if="openId === s.id"><td colspan="6"><div class="card md" v-html="md(bodies[s.id] || '')"></div></td></tr>
      </template>
    </tbody></table></div>

    <div v-if="show" class="modal-bg" @click.self="show = false"><form class="modal col" @submit.prevent="save">
      <h3 style="margin:0">编辑技能 {{ editing?.id }}</h3>
      <div class="row"><label class="f grow"><span>名称</span><input v-model="f.name" required /></label>
        <label class="f grow"><span>分类</span><input v-model="f.category" /></label></div>
      <label class="f"><span>输入输出</span><input v-model="f.io" /></label>
      <label class="f"><span>摘要</span><textarea v-model="f.summary" rows="3"></textarea></label>
      <label class="f"><span>正文（Markdown）</span><textarea v-model="f.body" rows="18"></textarea></label>
      <div v-if="bodyLoading" class="muted small">正文加载中…</div>
      <div v-if="err" class="err">{{ err }}</div>
      <div class="row"><button class="primary" :disabled="saving">{{ saving ? '保存中…' : '保存' }}</button><button type="button" @click="show = false">取消</button></div>
    </form></div>
  </div>
</template>
