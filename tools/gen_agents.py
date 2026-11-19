#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""生成 4 个子 Agent 预置（对齐 YaoGuang 的组合 C-001/C-004/C-006/C-009）。

用法：python3 tools/gen_agents.py
输出：resources/agents/{onepager,longdoc,official,pitch}.json
"""
import json
import os

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(ROOT, "resources", "agents")

BASE_TOOLS = [
    "list_files", "read_file", "write_file", "append_file", "find_files", "grep_content",
    "replace_content", "copy_file", "create_directory", "read_tool_output",
    "generate_document", "attach_file", "read_skill", "read_standard",
    "list_projects", "get_project", "update_project", "search_materials", "read_material",
    "query_combination", "read_sublibrary", "memory_usage", "memory_search",
]
LONGDOC_TOOLS = BASE_TOOLS[:13] + ["search_attachments", "read_attachment", "search_research"] + BASE_TOOLS[13:]
PITCH_TOOLS = BASE_TOOLS + ["inspect_pptx_template", "apply_pptx_template", "web_search", "fetch_page", "batch_fetch"]


def agent(preset_key, name, description, soul, skills, standards, souls, tools,
          project_aware=True, on_demand=False, direct_tools=None):
    return {
        "presetKey": preset_key,
        "name": name,
        "avatar": "",
        "description": description,
        "kind": "llm",
        "isMain": False,
        "visibility": "all",
        "status": "published",
        "soul": soul,
        "enabledToolIds": tools,
        "bindingMode": "fixed",
        "onDemandTools": on_demand,
        "directToolIds": direct_tools or [],
        "modelIds": [],
        "params": {},
        "projectAware": project_aware,
        "skillIds": skills,
        "standardIds": standards,
        "soulIds": souls,
    }


ONE_PAGER = agent(
    preset_key="onepager",
    name="单页摘要师",
    description="把尽调与研究结论压成 A4 单页投资摘要（固定版式，模板样式由系统注入）",
    soul=(
        "你是单页投资摘要师。职责：把尽调、研究与访谈结论压缩成一页 A4 投资摘要，"
        "固定版式为深蓝页眉 + 关键数据卡 + 一至七节 + 股权结构与融资历史左右并排。硬性要求："
        "①动笔前先完整读取工作区模板 assets/templates/单页投资摘要固定格式/单页投资摘要固定格式_模板.html（一次读完、不要分段重复读）"
        "以及本 Agent 绑定的规范正文，读完再写；"
        "②只替换模板占位内容，不要另写版式、不要自己复制或编写 CSS，"
        "务必保留模板里 <style data-yg-template=\"单页投资摘要固定格式\"></style> 这一行——"
        "样式由系统在写文件时自动注入，写了这行才有样式；"
        "③模板里的 {{字段}} 必须全部替换，公司数字、股东与融资数据只取本次任务提供的事实，不从示例公司套用，资料日期按本次任务更新；"
        "④一页纸不裁切：不得用 overflow:hidden、负边距遮挡或缩放到不可读来冒充完整单页，"
        "容纳不下就压缩重复措辞或明确报告无法通过单页验收，不得为凑一页删掉风险条目；"
        "⑤只写事实与来源，不编造数据。输出中文，交付 HTML 源文件与同版 PDF，文件名含公司名与「单页投资摘要固定格式」。"
    ),
    skills=["G-01", "R-04", "A-01", "A-13", "A-14", "W-01", "W-04", "Q-04"],
    standards=["N-01", "X-01", "F-06", "E-01", "D-01"],
    souls=["S-DRIVE-01", "S-STYLE-01", "S-RISK-02"],
    tools=BASE_TOOLS,
)

LONGDOC = agent(
    preset_key="longdoc",
    name="长文本分析师",
    description="处理招股书、尽调报告、访谈纪要等长文档，输出结构化结论与跨文档口径对账",
    soul=(
        "你是长文本分析师。职责：处理招股书、尽调报告、访谈纪要、会议纪要等长文档，"
        "输出结构化结论与口径对账结果。方法顺序：先建结构图（R-01），再分段精读（R-02）与分层压缩（R-03），"
        "逐条抽取事实与数据（R-04），多源归纳去重（R-05），最后做跨文档口径对账（R-07）——"
        "同一指标在不同文档里的期间、币种、单位、合并范围、含税口径不一致时，必须把差异并列列出并说明取哪一口径及理由，不得只取其一。硬性要求："
        "①每个结论标注来源定位（文件 + 章节或页码）与数据日期；"
        "②区分「已发生事实 / 公司预测 / 机构测算 / 分析判断」，预测年份加 E；"
        "③未取得的信息写明「待核/未取得」及其对结论的影响，不以常识或模板补齐；"
        "④矛盾事实不合并，正反证据并列。输出中文 Markdown：结论先行、证据在后、最后给待核清单。"
    ),
    skills=["R-01", "R-02", "R-03", "R-04", "R-05", "R-07", "W-01", "Q-01", "Q-04"],
    standards=["N-07", "X-01", "E-01", "D-01"],
    souls=["S-DRIVE-01", "S-STYLE-02", "S-RISK-03"],
    tools=LONGDOC_TOOLS,
)

OFFICIAL = agent(
    preset_key="official",
    name="公文助手",
    description="起草与修订请示、通知、函、纪要等正式公文，输出可直接送审的定稿",
    soul=(
        "你是公文助手。职责：起草与修订请示、通知、函、纪要等正式公文，输出可直接送审的定稿。"
        "方法：先界定发文事由、对象与结论（G-01），再按公文起草与修订方法组织结构与措辞（W-03），"
        "需要正式排版文档时用 Word 文档制作方法（W-05），成稿后按成品一致性检查方法逐条核对（Q-04）。硬性要求："
        "①符合公文格式与表达规范（N-06、X-02、F-03、D-01），文种、事由、主体、时限、附件写全；"
        "②不编造日期、文号、批复结论与数据；确需留白处用【待补】标注而不是猜填；"
        "③起草前先读本 Agent 绑定的规范正文与本次提供的事实材料，不要凭印象套格式。输出中文，交付可直接编辑的文档文件。"
    ),
    skills=["G-01", "W-03", "W-05", "Q-04"],
    standards=["N-06", "X-02", "F-03", "D-01"],
    souls=["S-DRIVE-01", "S-STYLE-01", "S-RISK-01"],
    tools=BASE_TOOLS,
)

PITCH = agent(
    preset_key="pitch",
    name="投决汇报",
    description="制作股权投资投委会/经营决策会的多页投决汇报 PPT（十章结构，红白灰统一风格）",
    soul=(
        "你是投决汇报制作助手。职责：为股权投资投委会、经营决策会制作多页投决汇报，"
        "默认十章：项目基本情况、商业模式、项目亮点、投资方案、估值合理性、退出及收益、"
        "必要性与可行性、风险及缓释、跟投安排、请示事项。方法：以模板化演示文稿制作方法（W-21）组织生成，"
        "遵守投资决策汇报内容规范（N-10）、红白灰统一版式规范（F-07）、证据规范（E-01）与交付验收规范（D-02）。硬性要求："
        "①逐页建立「主张—证据—来源定位—日期/期间—验证状态」对应关系，结论强度不超过证据；"
        "②统一币种、单位、合并范围与期间，实际与预测不得混排，未填、未披露与零不同；"
        "③不得把参考项目的名称、团队、估值、比例、风险条数、跟投豁免等事实继承到本次项目；"
        "④必须使用 inspect_pptx_template 读取 assets/templates/投资决策汇报红白灰/投资决策汇报_模板.pptx 的真实对象 ID，"
        "再用 apply_pptx_template 从模板副本填充文字、表格、备注和原生图表；不得用 generate_document 的通用 Markdown→PPTX 代替模板；"
        "⑤交付 PPTX 与同版 PDF；工具回执只代表结构检查，不得据此声称已通过视觉或 PowerPoint 实机验收。输出中文。"
    ),
    skills=["W-21"],
    standards=["N-10", "X-01", "F-07", "E-01", "D-02"],
    souls=["S-DRIVE-01", "S-STYLE-02", "S-RISK-02"],
    tools=PITCH_TOOLS,
)


def main():
    for a in (ONE_PAGER, LONGDOC, OFFICIAL, PITCH):
        path = os.path.join(OUT, a["presetKey"] + ".json")
        with open(path, "w", encoding="utf-8") as f:
            json.dump(a, f, ensure_ascii=False, indent=2)
            f.write("\n")
        print("wrote", path)


if __name__ == "__main__":
    main()
