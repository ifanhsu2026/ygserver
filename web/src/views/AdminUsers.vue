<script setup>
import { ref, reactive, onMounted } from 'vue'
import { get, post, put, del, fmtSize } from '../api'
import { useAuth } from '../store'

const auth = useAuth(); const list = ref([]); const show = ref(false); const f = reactive({ login: '', displayName: '', role: 'user', password: '', quotaGb: 0 }); const err = ref(''); const shown = ref(null)
const edit = ref(null); const ef = reactive({ login: '', displayName: '' }); const eerr = ref('')
async function load() { list.value = await get('/admin/users') }
async function create() {
  err.value = ''
  try { const r = await post('/admin/users', { login: f.login, displayName: f.displayName, role: f.role, password: f.password || null, quotaBytes: Math.round(f.quotaGb * 1073741824) }); show.value = false; if (r.generatedPassword) shown.value = { login: f.login, pw: r.generatedPassword }; Object.assign(f, { login: '', displayName: '', password: '', quotaGb: 0 }); load() } catch (e) { err.value = e.message }
}
async function act(u, verb) { try { const r = await post(`/admin/users/${u.id}/${verb}`, {}); if (r.generatedPassword) shown.value = { login: u.login, pw: r.generatedPassword }; if (r.cancelledRuns) auth.notify(`已取消 ${r.cancelledRuns} 个运行中的任务`); load() } catch (e) { auth.notify(e.message) } }
async function role(u) { try { await put(`/admin/users/${u.id}`, { role: u.role === 'admin' ? 'user' : 'admin' }); load() } catch (e) { auth.notify(e.message) } }
async function quota(u) { const v = prompt('磁盘配额（GB，0 = 系统默认）', Math.round(u.quotaBytes / 1073741824)); if (v != null) { await put(`/admin/users/${u.id}`, { quotaBytes: Math.round(+v * 1073741824) }); load() } }
function openEdit(u) { edit.value = u; ef.login = u.login; ef.displayName = u.displayName; eerr.value = '' }
async function saveEdit() {
  eerr.value = ''
  try { await put(`/admin/users/${edit.value.id}`, { login: ef.login, displayName: ef.displayName }); edit.value = null; auth.notify('账号信息已保存'); load() } catch (e) { eerr.value = e.message }
}
async function remove(u) {
  if (!confirm(`确定删除账号「${u.login}」（uid ${u.uid}）吗？\n删除后立即下线、无法登录；其数据目录保留在服务器上以便找回，uid 不回收复用。`)) return
  try { const r = await del(`/admin/users/${u.id}`); if (r.cancelledRuns) auth.notify(`已取消 ${r.cancelledRuns} 个运行中的任务`); auth.notify('账号已删除'); load() } catch (e) { auth.notify(e.message) }
}
onMounted(load)
</script>

<template>
  <div style="padding:16px;max-width:1100px;margin:0 auto" class="col">
    <div class="row"><h2 style="margin:0">账号</h2><span class="muted small">uid 由系统生成且永不更改；登录名与显示名可改；删除账号会立即下线并取消其运行中的任务，数据目录留盘。</span><button class="primary right" @click="show = true">+ 新建账号</button></div>
    <div v-if="shown" class="card" style="border-color:var(--warn)">账号 <b>{{ shown.login }}</b> 的一次性密码：<code style="user-select:all">{{ shown.pw }}</code>（仅显示这一次，请当面交付）<button class="link" @click="shown = null">关闭</button></div>
    <div class="card" style="overflow:auto"><table><thead><tr><th>uid</th><th>登录名</th><th>显示名</th><th>角色</th><th>状态</th><th>已用 / 配额</th><th></th></tr></thead><tbody>
      <tr v-for="u in list" :key="u.id"><td><code class="small" style="user-select:all">{{ u.uid }}</code></td><td>{{ u.login }}</td><td>{{ u.displayName }}</td><td>{{ u.role === 'admin' ? '管理员' : '用户' }}</td><td><span class="tag" :class="u.status === 'active' ? 'ok' : 'bad'">{{ u.status === 'active' ? '正常' : '已停用' }}</span></td>
        <td class="small">{{ fmtSize(u.usedBytes) }} / {{ u.quotaBytes ? fmtSize(u.quotaBytes) : '默认' }}</td>
        <td style="white-space:nowrap"><button class="link" @click="openEdit(u)">编辑</button>
          <button v-if="u.status === 'active'" class="link danger" @click="act(u, 'disable')">停用</button><button v-else class="link" @click="act(u, 'enable')">启用</button>
          <button class="link" @click="act(u, 'reset-password')">重置密码</button><button class="link" @click="act(u, 'logout')">强制下线</button><button class="link" @click="role(u)">{{ u.role === 'admin' ? '降为用户' : '升为管理员' }}</button><button class="link" @click="quota(u)">配额</button><button class="link danger" @click="remove(u)">删除</button></td></tr></tbody></table></div>
    <div v-if="show" class="modal-bg" @click.self="show = false"><form class="modal col" @submit.prevent="create"><h3 style="margin:0">新建账号</h3>
      <label class="f"><span>登录名</span><input v-model="f.login" required /></label><label class="f"><span>显示名</span><input v-model="f.displayName" /></label>
      <label class="f"><span>角色</span><select v-model="f.role"><option value="user">普通用户</option><option value="admin">管理员</option></select></label>
      <label class="f"><span>初始密码（留空则自动生成）</span><input v-model="f.password" type="password" autocomplete="new-password" /></label>
      <label class="f"><span>磁盘配额 GB（0 = 系统默认）</span><input v-model.number="f.quotaGb" type="number" min="0" /></label>
      <div v-if="err" class="err">{{ err }}</div><div class="row"><button class="primary">创建</button><button type="button" @click="show = false">取消</button></div></form></div>
    <div v-if="edit" class="modal-bg" @click.self="edit = null"><form class="modal col" @submit.prevent="saveEdit"><h3 style="margin:0">编辑账号 <span class="muted small">uid {{ edit.uid }}</span></h3>
      <label class="f"><span>登录名</span><input v-model="ef.login" required /></label>
      <label class="f"><span>显示名</span><input v-model="ef.displayName" /></label>
      <div class="muted small">uid 固定不可改；改登录名不影响已登录的会话。</div>
      <div v-if="eerr" class="err">{{ eerr }}</div><div class="row"><button class="primary">保存</button><button type="button" @click="edit = null">取消</button></div></form></div>
  </div>
</template>
