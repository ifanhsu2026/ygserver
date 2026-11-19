<script setup>
import { ref, reactive, computed, onMounted } from 'vue'
import { get, post, put, del } from '../api'
import { useAuth } from '../store'

const auth = useAuth()
const AXES = [{ key: 'drive', label: '驱动' }, { key: 'style', label: '风格' }, { key: 'risk', label: '风险' }, { key: 'free', label: '自由' }]
const SRC = { builtin: '内置', optional: '可选包', user: '自建' }

const list = ref([]); const loading = ref(true); const err = ref('')
const show = ref(false); const editing = ref(null); const saving = ref(false)
const f = reactive({ name: '', axis: 'drive', summary: '', content: '', enabled: true })

const groups = computed(() => {
  const m = {}
  for (const s of list.value) { const p = s.axis || 'other'; (m[p] ||= []).push(s) }
  const order = AXES.map(a => a.key)
  return Object.keys(m).sort((a, b) => {
    const ia = order.indexOf(a), ib = order.indexOf(b)
    return (ia < 0 ? 99 : ia) - (ib < 0 ? 99 : ib)
  }).map(p => ({ key: p, label: AXES.find(a => a.key === p)?.label || '其他', items: m[p] }))
})

async function load() {
  loading.value = true; err.value = ''
  try { list.value = await get('/admin/resources/souls') }
  catch (e) { err.value = e.message; list.value = [] }
  finally { loading.value = false }
}
function open(s) {
  editing.value = s || null; err.value = ''
  Object.assign(f, s ? { name: s.name, axis: s.axis, summary: s.summary, content: s.content, enabled: s.enabled } : { name: '', axis: 'drive', summary: '', content: '', enabled: true })
  show.value = true
}
async function save() {
  err.value = ''; saving.value = true
  const body = { name: f.name, axis: f.axis, summary: f.summary, content: f.content, enabled: f.enabled }
  try {
    editing.value ? await put('/admin/resources/souls/' + encodeURIComponent(editing.value.id), body) : await post('/admin/resources/souls', body)
    show.value = false; auth.notify('已保存'); await load()
  } catch (e) { err.value = e.message } finally { saving.value = false }
}
async function toggle(s) {
  try {
    await put('/admin/resources/souls/' + encodeURIComponent(s.id), { name: s.name, axis: s.axis, summary: s.summary, content: s.content, enabled: !s.enabled })
    await load()
  } catch (e) { auth.notify(e.message) }
}
async function remove(s) {
  if (!confirm(`删除性格条目「${s.name}」？引用它的 Agent 会失去这条绑定。`)) return
  try { await del('/admin/resources/souls/' + encodeURIComponent(s.id)); auth.notify('已删除'); await load() }
  catch (e) { auth.notify(e.message) }
}
onMounted(load)
</script>

<template>
  <div style="padding:16px;max-width:1100px;margin:0 auto" class="col">
    <div class="row wrap"><h2 style="margin:0">性格库</h2>
      <span class="muted small">性格是每轮都生效的稳定倾向，不能靠检索触发。</span>
      <button class="primary right" @click="open()">+ 新增性格</button></div>

    <div class="card col"><strong>同轴互斥</strong>
      <div class="muted small">同一性格轴只能给一个 Agent 绑定一条：同轴两条会让 Agent 自相矛盾。绑定与校验在「Agent 管理 → 编辑 → 提示词」页进行，保存前会再校验一次。</div></div>

    <div v-if="err" class="err">{{ err }} <button class="link" @click="load">重试</button></div>

    <div v-if="loading" class="card muted">加载中…</div>
    <div v-else-if="!list.length" class="card muted">还没有性格条目。点右上角「新增性格」建一条。</div>

    <div v-for="g in groups" :key="g.key" class="col">
      <div class="row wrap"><strong>{{ g.label }}</strong><span class="tag">{{ g.key }}</span><span class="muted small">{{ g.items.length }} 条</span></div>
      <div v-for="s in g.items" :key="s.id" class="card col">
        <div class="row wrap">
          <strong>{{ s.name }}</strong>
          <span class="tag">{{ s.axisLabel || g.label }}</span>
          <span class="tag" :class="s.source === 'builtin' ? '' : 'warn'">{{ SRC[s.source] || s.source }}</span>
          <span class="tag" :class="s.enabled ? 'ok' : 'bad'">{{ s.enabled ? '启用' : '停用' }}</span>
          <span v-if="s.edited" class="tag warn">已编辑</span>
          <span class="right"></span>
          <button class="link" @click="toggle(s)">{{ s.enabled ? '停用' : '启用' }}</button>
          <button class="link" @click="open(s)">编辑</button>
          <button class="link danger" @click="remove(s)">删除</button>
        </div>
        <div class="small muted">{{ s.summary }}</div>
        <details><summary class="small">内容全文</summary><pre style="white-space:pre-wrap" class="small">{{ s.content }}</pre></details>
      </div>
    </div>

    <div v-if="show" class="modal-bg" @click.self="show = false"><form class="modal col" @submit.prevent="save">
      <h3 style="margin:0">{{ editing ? `编辑性格条目 ${editing.id}` : '新增性格条目' }}</h3>
      <div class="row"><label class="f grow"><span>名称</span><input v-model="f.name" required /></label>
        <label class="f"><span>性格轴</span><select v-model="f.axis"><option v-for="a in AXES" :key="a.key" :value="a.key">{{ a.label }}</option></select></label></div>
      <label class="f"><span>摘要</span><textarea v-model="f.summary" rows="2"></textarea></label>
      <label class="f"><span>内容（每轮注入的行为倾向）</span><textarea v-model="f.content" rows="12"></textarea></label>
      <label class="row" style="gap:6px"><input v-model="f.enabled" type="checkbox" style="width:auto" /> 启用（停用后不注入任何 Agent）</label>
      <div v-if="err" class="err">{{ err }}</div>
      <div class="row"><button class="primary" :disabled="saving">{{ saving ? '保存中…' : '保存' }}</button><button type="button" @click="show = false">取消</button></div>
    </form></div>
  </div>
</template>
