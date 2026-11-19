<script setup>
import { ref, reactive, onMounted, watch } from 'vue'
import { get, post, put, del } from '../api'

const props = defineProps({ url: String, cols: Array, fields: Array, defaults: { type: Object, default: () => ({}) }, title: String, extra: Boolean })
const emit = defineEmits(['changed'])
const rows = ref([]); const show = ref(false); const form = reactive({}); const editing = ref(null); const err = ref('')

const fmtCell = (r, c) => { const v = r[c.key]; if (c.fmt) return c.fmt(v, r); if (v == null || v === '') return ''; if (/At$|Date$|Due$/.test(c.key)) return new Date(v).toLocaleDateString('zh-CN'); return Array.isArray(v) ? v.join('、') : v }
async function load() { rows.value = await get(props.url); emit('changed') }
function open(r) {
  editing.value = r || null; err.value = ''
  for (const k of Object.keys(form)) delete form[k]
  Object.assign(form, { ...props.defaults }, r ? JSON.parse(JSON.stringify(r)) : {})
  for (const f of props.fields) if (f.type === 'date' && form[f.key]) form[f.key] = String(form[f.key]).slice(0, 10)
  show.value = true
}
async function save() {
  err.value = ''
  const body = { ...form }
  for (const f of props.fields) {
    if (f.type === 'date') body[f.key] = form[f.key] ? new Date(form[f.key] + 'T00:00:00Z').toISOString() : null
    if (f.type === 'number') body[f.key] = Number(form[f.key])
    if (f.type === 'lines') body[f.key] = String(Array.isArray(form[f.key]) ? form[f.key].join('\n') : form[f.key] || '').split('\n').map((s) => s.trim()).filter(Boolean)
  }
  try { editing.value ? await put(`${props.url}/${editing.value.id}`, { ...body, expectedVersion: editing.value.version }) : await post(props.url, body); show.value = false; await load() } catch (e) { err.value = e.message }
}
async function remove(r) { if (!confirm('确定删除？')) return; try { await del(`${props.url}/${r.id}`); await load() } catch (e) { alert(e.message) } }
onMounted(load); watch(() => props.url, load)
defineExpose({ load })
</script>

<template>
  <div class="col">
    <div class="row"><strong>{{ title }}</strong><span class="muted small">{{ rows.length }} 条</span><slot name="actions" /><button class="primary right" @click="open()">+ 新增</button></div>
    <div class="card" style="overflow:auto">
      <table>
        <thead><tr><th v-for="c in cols" :key="c.key">{{ c.label }}</th><th style="width:90px"></th></tr></thead>
        <tbody>
          <tr v-for="r in rows" :key="r.id">
            <td v-for="c in cols" :key="c.key"><span :class="c.cls ? c.cls(r) : ''">{{ fmtCell(r, c) }}</span></td>
            <td><button class="link" @click="open(r)">编辑</button><button class="link danger" @click="remove(r)">删</button></td>
          </tr>
          <tr v-if="!rows.length"><td :colspan="cols.length + 1" class="muted" style="text-align:center">暂无</td></tr>
        </tbody>
      </table>
    </div>
    <div v-if="show" class="modal-bg" @click.self="show = false">
      <form class="modal col" @submit.prevent="save">
        <h3 style="margin:0">{{ editing ? '编辑' : '新增' }}{{ title }}</h3>
        <label v-for="f in fields" :key="f.key" class="f"><span>{{ f.label }}</span>
          <select v-if="f.options" v-model="form[f.key]"><option v-for="o in f.options" :key="o">{{ o }}</option></select>
          <textarea v-else-if="f.type === 'text' || f.type === 'lines'" v-model="form[f.key]" rows="3"></textarea>
          <input v-else v-model="form[f.key]" :type="f.type || 'text'" :required="f.required" />
        </label>
        <div v-if="err" class="err">{{ err }}</div>
        <div class="row"><button class="primary">保存</button><button type="button" @click="show = false">取消</button></div>
      </form>
    </div>
  </div>
</template>
