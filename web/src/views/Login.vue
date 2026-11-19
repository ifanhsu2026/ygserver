<script setup>
import { ref } from 'vue'
import { useRouter } from 'vue-router'
import { useAuth } from '../store'
const auth = useAuth(); const router = useRouter()
const login = ref(''); const password = ref(''); const err = ref(''); const busy = ref(false)
async function submit() {
  err.value = ''; busy.value = true
  try { await auth.login(login.value, password.value); router.push('/') } catch (e) { err.value = e.message } finally { busy.value = false }
}
</script>
<template>
  <div class="auth-page">
    <div class="auth-layout">
      <section class="auth-intro">
        <div class="auth-brand"><span class="auth-brand-mark">YG</span><strong>YGServer</strong></div>
        <div>
          <div class="eyebrow">Investment intelligence</div>
          <h1>让研究、判断与项目推进<br /><span>在同一条工作流里。</span></h1>
          <p>连接 Agent 研究能力与创投项目管理，让每一份证据、每一个结论和每一项跟进都有清晰去向。</p>
        </div>
        <div class="auth-points"><span>研究协作</span><span>证据留痕</span><span>项目闭环</span></div>
      </section>
      <form class="auth-card col" @submit.prevent="submit">
        <div class="auth-form-heading">
          <span class="auth-form-kicker">欢迎回来</span>
          <h2>登录工作台</h2>
          <p>使用你的 YGServer 账号继续</p>
        </div>
        <label class="f"><span>账号</span><input v-model="login" autocomplete="username" placeholder="请输入账号" autofocus required /></label>
        <label class="f"><span>密码</span><input v-model="password" type="password" autocomplete="current-password" placeholder="请输入密码" required /></label>
        <div v-if="err" class="err auth-error" role="alert">{{ err }}</div>
        <button class="primary auth-submit" :disabled="busy">{{ busy ? '正在登录…' : '登录' }}</button>
        <div class="auth-footnote">安全连接 · 会话保护 · 个性化工作区</div>
      </form>
    </div>
  </div>
</template>
