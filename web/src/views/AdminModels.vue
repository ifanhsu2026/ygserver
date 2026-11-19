<script setup>
import { ref, reactive, onMounted } from 'vue'
import { get, post, put, del } from '../api'
import { useAuth } from '../store'

const auth = useAuth()
const list = ref([]); const show = ref(false); const editing = ref(null); const err = ref(''); const testing = ref(null); const found = ref([])
const blank = () => ({ name: '', protocol: 'openai', baseUrl: '', model: '', contextWindow: 128000, maxOutput: 8192, supportsTools: true, supportsVision: false, supportsReasoning: false, concurrency: 4, timeoutSec: 300, fallbackModelId: null, enabled: true, isDefault: false })
const f = reactive(blank()); const apiKey = ref('')

async function load() { list.value = await get('/admin/models') }
function open(m) { editing.value = m || null; Object.assign(f, blank(), m || {}); apiKey.value = ''; err.value = ''; found.value = []; show.value = true }
async function save() {
  err.value = ''
  const body = { model: { ...f, contextWindow: +f.contextWindow, maxOutput: +f.maxOutput, concurrency: +f.concurrency, timeoutSec: +f.timeoutSec }, apiKey: apiKey.value || null }
  try { editing.value ? await put(`/admin/models/${editing.value.id}`, body) : await post('/admin/models', body); show.value = false; await load() } catch (e) { err.value = e.message }
}
async function remove(m) { try { if (confirm(`删除模型「${m.name}」？`)) { await del(`/admin/models/${m.id}`); load() } } catch (e) { auth.notify(e.message) } }
async function toggle(m) { await put(`/admin/models/${m.id}`, { model: { ...m, enabled: !m.enabled }, apiKey: null }); load() }
async function test(m) { testing.value = { name: m.name, items: null }; try { testing.value = { name: m.name, ...(await post(`/admin/models/${m.id}/test`)) } } catch (e) { testing.value = { name: m.name, items: [{ item: '测试', ok: false, detail: e.message }] } } }
const GO_DEFAULT_URL = 'https://opencode.ai/inference/go/openai/v1'
function onProtocolChange() {
  if (f.protocol === 'opencodego' && !f.baseUrl.trim()) f.baseUrl = GO_DEFAULT_URL
}
async function fetchList() { err.value = ''; try { found.value = await post('/admin/models/fetch-list', { baseUrl: f.baseUrl, apiKey: apiKey.value || null, modelId: editing.value?.id || null, protocol: f.protocol }) } catch (e) { err.value = e.message } }
onMounted(load)
</script>

<template>
  <div style="padding:16px;max-width:1200px;margin:0 auto" class="col">
    <div class="row"><h2 style="margin:0">模型池</h2><span class="muted small">用户不能新增模型或密钥；Agent 绑定这里的模型。密钥只写不读。</span><button class="primary right" @click="open()">+ 新增模型</button></div>
    <div class="card" style="overflow:auto"><table><thead><tr><th>名称</th><th>协议</th><th>模型</th><th>地址</th><th>密钥</th><th>能力</th><th>状态</th><th></th></tr></thead><tbody>
      <tr v-for="m in list" :key="m.id"><td>{{ m.name }} <span v-if="m.isDefault" class="tag ok">默认</span></td><td>{{ m.protocol }}</td><td>{{ m.model }}</td><td class="small">{{ m.baseUrl }}</td>
        <td class="small">{{ m.hasKey ? m.apiKeyMask : '（无）' }}</td><td class="small">{{ Math.round(m.contextWindow / 1000) }}K<span v-if="m.supportsTools"> · 工具</span><span v-if="m.supportsReasoning"> · 推理</span></td>
        <td><span class="tag" :class="m.enabled ? 'ok' : 'bad'">{{ m.enabled ? '启用' : '停用' }}</span></td>
        <td style="white-space:nowrap"><button class="link" @click="test(m)">测试</button><button class="link" @click="open(m)">编辑</button><button class="link" @click="toggle(m)">{{ m.enabled ? '停用' : '启用' }}</button><button class="link danger" @click="remove(m)">删除</button></td></tr>
      <tr v-if="!list.length"><td colspan="8" class="muted" style="text-align:center">尚未配置模型。先新增一个模型，再到 Agent 页发布 Agent。</td></tr></tbody></table></div>

    <div v-if="testing" class="modal-bg" @click.self="testing = null"><div class="modal col"><h3 style="margin:0">测试：{{ testing.name }}</h3>
      <div v-if="!testing.items" class="muted">测试中…</div>
      <div v-for="i in testing.items" :key="i.item"><span class="tag" :class="i.ok ? 'ok' : 'bad'">{{ i.ok ? '通过' : '失败' }}</span> <b>{{ i.item }}</b><div class="small muted">{{ i.detail }}</div></div>
      <button @click="testing = null">关闭</button></div></div>

    <div v-if="show" class="modal-bg" @click.self="show = false"><form class="modal col" @submit.prevent="save">
      <h3 style="margin:0">{{ editing ? '编辑' : '新增' }}模型</h3>
      <div class="row"><label class="f grow"><span>名称</span><input v-model="f.name" required /></label><label class="f"><span>协议</span><select v-model="f.protocol" @change="onProtocolChange"><option value="openai">OpenAI 兼容</option><option value="opencode">OpenCode</option><option value="opencodego">OpenCode Go</option></select></label></div>
      <label class="f"><span>Base URL（如 https://api.example.com/v1）</span><input v-model="f.baseUrl" required /></label>
      <label class="f"><span>API Key{{ editing ? '（留空表示不修改）' : '' }}</span><input v-model="apiKey" type="password" autocomplete="off" /></label>
      <div class="row"><label class="f grow"><span>模型 ID</span><input v-model="f.model" required list="found" /></label><button type="button" @click="fetchList">获取模型列表</button></div>
      <datalist id="found"><option v-for="x in found" :key="x" :value="x" /></datalist>
      <div class="row"><label class="f grow"><span>上下文窗口</span><input v-model="f.contextWindow" type="number" /></label><label class="f grow"><span>最大输出</span><input v-model="f.maxOutput" type="number" /></label>
        <label class="f grow"><span>并发</span><input v-model="f.concurrency" type="number" /></label><label class="f grow"><span>超时(秒)</span><input v-model="f.timeoutSec" type="number" /></label></div>
      <div class="row wrap"><label><input v-model="f.supportsTools" type="checkbox" style="width:auto" /> 支持工具调用</label><label><input v-model="f.supportsReasoning" type="checkbox" style="width:auto" /> 支持推理档位</label>
        <label><input v-model="f.supportsVision" type="checkbox" style="width:auto" /> 多模态</label><label><input v-model="f.enabled" type="checkbox" style="width:auto" /> 启用</label><label><input v-model="f.isDefault" type="checkbox" style="width:auto" /> 设为默认</label></div>
      <label class="f"><span>备用模型（断流熔断时切换）</span><select v-model="f.fallbackModelId"><option :value="null">不配置</option><option v-for="m in list.filter((x) => x.id !== editing?.id)" :key="m.id" :value="m.id">{{ m.name }}</option></select></label>
      <div v-if="err" class="err">{{ err }}</div><div class="row"><button class="primary">保存</button><button type="button" @click="show = false">取消</button></div></form></div>
  </div>
</template>
