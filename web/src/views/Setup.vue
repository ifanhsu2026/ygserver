<script setup>
import { reactive, ref } from 'vue'
import { useRouter } from 'vue-router'
import { post } from '../api'
import { useAuth } from '../store'
const auth = useAuth(); const router = useRouter()
const f = reactive({ code: '', login: 'admin', displayName: '管理员', password: '' }); const err = ref('')
async function submit() {
  err.value = ''
  try { await post('/setup', f); auth.needsSetup = false; await auth.login(f.login, f.password); router.push('/admin/models') } catch (e) { err.value = e.message }
}
</script>
<template>
  <div class="auth-page">
    <div class="auth-layout">
      <section class="auth-intro">
        <div class="auth-brand"><span class="auth-brand-mark">YG</span><strong>YGServer</strong></div>
        <div>
          <div class="eyebrow">Workspace setup</div>
          <h1>从可靠的工作台开始<br /><span>构建你的投研体系。</span></h1>
          <p>初始化管理员账号后，即可配置模型、Agent、项目流程与团队协作。</p>
        </div>
        <div class="auth-points"><span>模型配置</span><span>权限管理</span><span>项目协作</span></div>
      </section>
      <form class="auth-card col" @submit.prevent="submit">
        <div class="auth-form-heading"><span class="auth-form-kicker">首次使用</span><h2>初始化管理员</h2><p>完成账号与安全设置</p></div>
        <div class="muted small setup-note">初始化码位于服务器 <code>data\config\init-code.txt</code>，也可查看 YGServer.exe 安装输出。</div>
        <label class="f"><span>初始化码</span><input v-model="f.code" placeholder="请输入服务器初始化码" required /></label>
        <div class="row setup-row"><label class="f grow"><span>登录名</span><input v-model="f.login" required /></label><label class="f grow"><span>显示名</span><input v-model="f.displayName" /></label></div>
        <label class="f"><span>密码</span><input v-model="f.password" type="password" placeholder="至少 10 位，含两类字符" autocomplete="new-password" required /></label>
        <div v-if="err" class="err auth-error">{{ err }}</div>
        <button class="primary auth-submit">创建管理员并进入</button>
      </form>
    </div>
  </div>
</template>
