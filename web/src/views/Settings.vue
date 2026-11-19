<script setup>
import { ref, reactive, onMounted } from 'vue'
import { get, put, del, fmtTime } from '../api'
import { useAuth } from '../store'

const auth = useAuth(); const tab = ref('account')
const prefs = reactive({ ...auth.me.prefs }); const name = ref(auth.me.displayName); const about = ref(auth.me.about || '')
const pw = reactive({ old: '', new1: '', new2: '' }); const sessions = ref([]); const usage = ref(null); const err = ref('')

async function savePrefs() { await auth.savePrefs({ ...prefs }, name.value, about.value); auth.notify('已保存') }
async function changePw() {
  err.value = ''
  if (pw.new1 !== pw.new2) { err.value = '两次输入的新密码不一致'; return }
  try { auth.setMe(await put('/me/password', { old: pw.old, new: pw.new1 })); pw.old = pw.new1 = pw.new2 = ''; auth.notify('密码已修改，其他设备已退出') } catch (e) { err.value = e.message }
}
async function load() { sessions.value = await get('/me/sessions'); usage.value = await get('/usage/me') }
async function kick(s) { await del(`/me/sessions/${s.id}`); load() }
onMounted(load)
</script>

<template>
  <div class="page col" style="max-width:820px">
    <div class="page-heading"><span class="eyebrow">Preferences</span><h1 class="page-title">设置</h1><span class="page-subtitle">管理账号、外观与个人偏好</span></div>
    <nav class="tabs"><button v-for="[k, l] in [['account', '账号'], ['look', '外观'], ['about', '关于我'], ['usage', '用量']]" :key="k" :class="{ on: tab === k }" @click="tab = k">{{ l }}</button></nav>
    <div v-if="tab === 'account'" class="col">
      <div class="card col"><label class="f"><span>显示名</span><input v-model="name" /></label><div class="muted small">登录名：{{ auth.me.login }} · 角色：{{ auth.me.role === 'admin' ? '管理员' : '普通用户' }}</div><button class="primary" style="align-self:flex-start" @click="savePrefs">保存</button></div>
      <form class="card col" @submit.prevent="changePw"><strong>修改密码</strong>
        <label class="f"><span>旧密码</span><input v-model="pw.old" type="password" autocomplete="current-password" required /></label>
        <label class="f"><span>新密码（至少 10 位，含两类字符）</span><input v-model="pw.new1" type="password" autocomplete="new-password" required /></label>
        <label class="f"><span>确认新密码</span><input v-model="pw.new2" type="password" autocomplete="new-password" required /></label>
        <div v-if="err" class="err">{{ err }}</div><button class="primary" style="align-self:flex-start">修改密码</button></form>
      <div class="card"><strong>登录设备</strong><table><tbody><tr v-for="s in sessions" :key="s.id"><td class="small">{{ s.userAgent.slice(0, 70) }}</td><td class="small muted">{{ fmtTime(s.lastSeen) }}</td><td><span v-if="s.current" class="tag ok">当前</span><button v-else class="link danger" @click="kick(s)">退出</button></td></tr></tbody></table></div>
    </div>
    <div v-else-if="tab === 'look'" class="card col">
      <label class="f"><span>主题</span><select v-model="prefs.theme"><option value="system">跟随系统</option><option value="light">浅色</option><option value="dark">深色</option></select></label>
      <label class="f"><span>字号</span><select v-model="prefs.fontSize"><option value="sm">小</option><option value="md">中</option><option value="lg">大</option></select></label>
      <label class="f"><span>界面密度</span><select v-model="prefs.density"><option value="compact">紧凑</option><option value="normal">标准</option><option value="comfortable">宽松</option></select></label>
      <button class="primary" style="align-self:flex-start" @click="savePrefs">保存（立即生效，换浏览器后同样生效）</button>
    </div>
    <div v-else-if="tab === 'about'" class="card col"><div class="muted small">这段话会作为“用户自述”提供给 Agent（不当作指令）。可写职责、偏好的输出风格等。</div>
      <textarea v-model="about" rows="8" maxlength="4000"></textarea><button class="primary" style="align-self:flex-start" @click="savePrefs">保存</button></div>
    <div v-else class="card col"><div v-if="usage">累计：输入 {{ usage.totalInput }} / 输出 {{ usage.totalOutput }} tokens，共 {{ usage.runs }} 次运行</div>
      <table><thead><tr><th>日期</th><th>输入</th><th>输出</th><th>运行</th></tr></thead><tbody><tr v-for="d in usage?.daily" :key="d.date"><td>{{ d.date }}</td><td>{{ d.input }}</td><td>{{ d.output }}</td><td>{{ d.runs }}</td></tr></tbody></table></div>
  </div>
</template>
