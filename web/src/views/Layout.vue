<script setup>
import { ref, onMounted } from 'vue'
import { useRouter } from 'vue-router'
import { get, post, fmtSize } from '../api'
import { useAuth } from '../store'
const auth = useAuth(); const router = useRouter(); const adminMenu = ref(null)
function closeAdmin() { if (adminMenu.value) adminMenu.value.open = false }
async function out() { await auth.logout(); router.push('/login') }

// 死链文件（已删除对话/运行留下的残留目录）：只提示不自动删，由归属用户确认
const orphans = ref([]); const showOrphans = ref(null)
async function loadOrphans() {
  try { orphans.value = await get('/me/orphans') || [] } catch { orphans.value = [] }
}
async function resolveOrphan(o, action) {
  try {
    await post('/me/orphans/resolve', { path: o.path, action })
    orphans.value = orphans.value.filter(x => x.path !== o.path)
    auth.notify(action === 'delete' ? `已删除 ${o.path}` : '已保留，之后不再提醒')
    if (!orphans.value.length) showOrphans.value = null
  } catch (e) { auth.notify(e.message) }
}
async function resolveAll(action) {
  for (const o of [...orphans.value]) await resolveOrphan(o, action)
}
onMounted(() => { if (auth.me) loadOrphans() })
</script>
<template>
  <div class="app-shell col">
    <header class="app-header">
      <router-link to="/chat" class="brand" aria-label="YGServer 首页">
        <span class="brand-mark">YG</span>
        <span class="brand-copy"><strong>YGServer</strong><small>智能投研工作台</small></span>
      </router-link>
      <nav class="main-nav" aria-label="主导航">
        <router-link to="/chat">对话</router-link>
        <router-link to="/projects">项目</router-link>
        <router-link to="/shared-projects">共享项目</router-link>
        <router-link to="/my-todos">我的待办</router-link>
        <router-link to="/project-facts">项目要素</router-link>
        <router-link to="/resources">研究资料</router-link>
      </nav>
      <details v-if="auth.isAdmin" ref="adminMenu" class="admin-menu">
        <summary class="nav-action">管理控制台<span class="chevron" /></summary>
        <div class="admin-popover">
          <div class="admin-caption">管理与配置</div>
          <div class="admin-grid">
            <router-link to="/admin/models" @click="closeAdmin"><strong>模型</strong><small>模型与接入配置</small></router-link>
            <router-link to="/admin/agents" @click="closeAdmin"><strong>Agent</strong><small>角色与能力管理</small></router-link>
            <router-link to="/admin/skills" @click="closeAdmin"><strong>技能</strong><small>方法技能库</small></router-link>
            <router-link to="/admin/standards" @click="closeAdmin"><strong>规范</strong><small>交付与内容规范</small></router-link>
            <router-link to="/admin/souls" @click="closeAdmin"><strong>性格</strong><small>Agent 表达风格</small></router-link>
            <router-link to="/admin/combinations" @click="closeAdmin"><strong>组合</strong><small>成品工作流</small></router-link>
            <router-link to="/admin/users" @click="closeAdmin"><strong>账号</strong><small>用户与权限</small></router-link>
            <router-link to="/admin/teams" @click="closeAdmin"><strong>团队</strong><small>团队与名册</small></router-link>
            <router-link to="/admin/system" @click="closeAdmin"><strong>系统</strong><small>运行与系统设置</small></router-link>
          </div>
        </div>
      </details>
      <div class="user-actions">
        <span class="user-chip hide-sm"><span class="avatar">{{ auth.me?.displayName?.slice(0, 1) || 'U' }}</span>{{ auth.me?.displayName }}</span>
        <router-link class="nav-action" to="/settings">设置</router-link>
        <button class="link logout" @click="out">退出</button>
      </div>
    </header>
    <main class="app-main grow">
      <div v-if="orphans.length && !showOrphans" class="orphan-bar row" style="align-items:center;gap:10px;padding:8px 20px;background:color-mix(in srgb,var(--warn,#c77d00) 12%,transparent);border-bottom:1px solid var(--line)">
        <span>发现 {{ orphans.length }} 个失效文件（来自已删除的对话/任务，共 {{ fmtSize(orphans.reduce((a,o)=>a+(o.size||0),0)) }}），</span>
        <button class="link" @click="showOrphans = true">去确认清理</button>
        <span class="muted small">不会自动删除</span>
      </div>
      <router-view />
    </main>
    <div v-if="showOrphans" class="modal-bg" @click.self="showOrphans = null">
      <div class="modal col" style="max-width:720px"><h3 style="margin:0">失效文件确认清理</h3>
        <div class="muted small">以下目录的归属对话或任务已被删除，文件仍留在服务器上（死链）。删除后不可恢复；选择保留则之后不再提醒。</div>
        <div class="col" style="max-height:320px;overflow:auto;border:1px solid var(--line);border-radius:8px;padding:6px">
          <div v-for="o in orphans" :key="o.path" class="row" style="gap:8px;padding:5px 6px;border-bottom:1px dashed var(--line)">
            <span class="tag" :class="o.kind === 'attachments' ? '' : 'ok'">{{ o.kind === 'attachments' ? '附件' : '任务' }}</span>
            <code class="small" style="flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap">{{ o.path }}</code>
            <span class="muted small">{{ fmtSize(o.size) }}</span>
            <button class="link danger" @click="resolveOrphan(o, 'delete')">删除</button>
            <button class="link" @click="resolveOrphan(o, 'keep')">保留</button>
          </div>
          <div v-if="!orphans.length" class="muted small" style="padding:6px">没有待确认的文件</div>
        </div>
        <div class="row"><button class="primary" @click="resolveAll('delete')">全部删除</button><button @click="resolveAll('keep')">全部保留</button><span style="flex:1"></span><button class="link" @click="showOrphans = null">关闭</button></div>
      </div>
    </div>
  </div>
</template>
<style scoped>
.app-shell { height:100%;gap:0 }
.app-header {
  position:relative;z-index:40;display:flex;align-items:center;gap:22px;min-height:66px;padding:10px 24px;
  background:color-mix(in srgb,var(--panel) 90%,transparent);border-bottom:1px solid var(--line);
  backdrop-filter:blur(16px);box-shadow:0 1px 8px #20315405;
}
.brand { display:flex;align-items:center;gap:10px;flex:none;color:var(--text) }
.brand:hover { color:var(--text) }
.brand-mark { display:grid;place-items:center;width:38px;height:38px;border-radius:12px;background:var(--gradient);color:#fff;font-size:.82rem;font-weight:800;letter-spacing:-.03em;box-shadow:0 7px 18px color-mix(in srgb,var(--accent) 25%,transparent) }
.brand-copy { display:flex;flex-direction:column;line-height:1.2 }
.brand-copy strong { font-size:1.06rem;letter-spacing:-.02em }
.brand-copy small { margin-top:4px;color:var(--muted);font-size:.68rem;letter-spacing:.08em }
.main-nav { display:flex;align-items:center;gap:4px;min-width:0 }
.main-nav a { position:relative;padding:8px 12px;border-radius:9px;color:var(--muted);font-weight:550;white-space:nowrap }
.main-nav a:hover { color:var(--text);background:var(--panel2) }
.main-nav a.router-link-active { color:var(--accent);background:var(--accent-soft) }
.main-nav a.router-link-active::after { content:'';position:absolute;left:12px;right:12px;bottom:-11px;height:2px;border-radius:2px;background:var(--accent) }
.admin-menu { position:relative;flex:none }
.admin-menu summary { list-style:none;user-select:none }
.admin-menu summary::-webkit-details-marker { display:none }
.admin-menu[open] summary { color:var(--accent);background:var(--accent-soft) }
.chevron { width:6px;height:6px;border-right:1.5px solid currentColor;border-bottom:1.5px solid currentColor;transform:rotate(45deg) translateY(-2px);transition:transform .18s ease }
.admin-menu[open] .chevron { transform:rotate(225deg) translate(-1px,-1px) }
.admin-popover { position:absolute;top:calc(100% + 12px);right:0;width:480px;padding:16px;background:var(--panel);border:1px solid var(--line);border-radius:16px;box-shadow:var(--shadow-md) }
.admin-caption { margin:0 4px 10px;color:var(--muted);font-size:.75rem;font-weight:650;letter-spacing:.08em }
.admin-grid { display:grid;grid-template-columns:repeat(3,1fr);gap:6px }
.admin-grid a { display:flex;flex-direction:column;gap:2px;padding:11px 12px;border-radius:10px;color:var(--text) }
.admin-grid a:hover,.admin-grid a.router-link-active { background:var(--accent-soft);color:var(--accent) }
.admin-grid small { color:var(--muted);font-size:.72rem }
.user-actions { display:flex;align-items:center;gap:12px;margin-left:auto;flex:none }
.user-chip { display:flex;align-items:center;gap:7px;max-width:150px;overflow:hidden;white-space:nowrap;text-overflow:ellipsis;color:var(--muted);font-size:.85rem }
.avatar { display:grid;place-items:center;width:28px;height:28px;border-radius:50%;background:var(--accent-soft);color:var(--accent);font-weight:700;flex:none }
.nav-action { display:flex;align-items:center;gap:8px;padding:8px 11px;border:1px solid var(--line);border-radius:10px;background:var(--panel);color:var(--muted);cursor:pointer;font:inherit;font-weight:550;white-space:nowrap }
.nav-action:hover { color:var(--accent);border-color:color-mix(in srgb,var(--accent) 35%,var(--line)) }
.logout { color:var(--muted) }
.app-main { overflow:auto;min-height:0 }
@media (max-width:1180px) {
  .app-header { gap:12px;padding:10px 16px }
  .brand-copy small { display:none }
  .main-nav a { padding:8px 9px }
  .user-chip { display:none }
}
@media (max-width:900px) {
  .app-header { flex-wrap:wrap;gap:8px 12px;padding:10px 14px }
  .main-nav { order:3;width:100%;overflow-x:auto;padding-bottom:2px }
  .main-nav a.router-link-active::after { bottom:-3px }
  .admin-menu { margin-left:auto }
  .user-actions { margin-left:0;gap:9px }
  .brand-copy small { display:block }
}
@media (max-width:560px) {
  .brand-copy small { display:none }
  .brand-mark { width:34px;height:34px;border-radius:10px }
  .nav-action { padding:7px 9px;font-size:.85rem }
  .logout { display:none }
  .admin-popover { position:fixed;left:12px;right:12px;top:62px;width:auto;max-height:75vh;overflow:auto }
  .admin-grid { grid-template-columns:repeat(2,1fr) }
}
</style>
