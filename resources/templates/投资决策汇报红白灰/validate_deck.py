#!/usr/bin/env python3
"""Basic portable PPTX draft/production checks. Requires python-pptx; not visual or financial QA."""
from pathlib import Path
from zipfile import ZipFile
from pptx import Presentation
import argparse,json,re,sys,hashlib

def validate(path,template=False):
 path=Path(path);p=Presentation(path);findings=[];objects=[]
 if abs(p.slide_width/p.slide_height-16/9)>.005:findings.append({'check':'aspect_ratio','detail':'expected 16:9'})
 with ZipFile(path) as z:
  bad=z.testzip()
  if bad:findings.append({'check':'zip_crc','part':bad})
  embeddings=[n for n in z.namelist() if n.startswith('ppt/embeddings/') and n.endswith('.xlsx')]
  for i,s in enumerate(p.slides,1):
   texts=[];tc=cc=0
   for sh in s.shapes:
    if sh.has_text_frame:texts.append(sh.text)
    if sh.has_table:
     tc+=1;texts.extend(c.text for row in sh.table.rows for c in row.cells)
    if sh.has_chart:
     cc+=1
     for se in sh.chart.series:
      try:texts.append(se.name)
      except (ValueError,AttributeError):pass
    # Minor decorative cover bleed is intentional; all content frames must remain inside.
    if sh.has_text_frame and sh.text or sh.has_table or sh.has_chart:
     tol=9144
     if min(sh.left,sh.top)<-tol or sh.left+sh.width>p.slide_width+tol or sh.top+sh.height>p.slide_height+tol:
      findings.append({'slide':i,'check':'frame_outside_canvas','shape':sh.name})
   if s.has_notes_slide:texts.append(s.notes_slide.notes_text_frame.text)
   if not template:
    joined='\n'.join(texts)
    for pattern in [r'【[^】]+】',r'\{\{[^}]+\}\}',r'演示收入指数',r'示例构成',r'\b待填\b']:
     if re.search(pattern,joined):findings.append({'slide':i,'check':'template_residue','pattern':pattern})
   objects.append({'slide':i,'native_tables':tc,'native_charts':cc})
  if sum(o['native_charts'] for o in objects)>len(embeddings):findings.append({'check':'chart_workbook_missing','detail':'fewer XLSX workbooks than native charts; inspect chart relationships'})
 return dict(file=str(path.resolve()),sha256=hashlib.sha256(path.read_bytes()).hexdigest(),mode='template' if template else 'production',slides=len(p.slides),dimensions_emu=[p.slide_width,p.slide_height],objects=objects,embedded_workbooks=len(embeddings),passed=not findings,findings=findings,limits=['Does not prove text fit, correct calculations, cache consistency, evidence completeness or target-app rendering.','In template mode, placeholders and demonstration values are intentionally permitted.'])
if __name__=='__main__':
 ap=argparse.ArgumentParser();ap.add_argument('pptx');ap.add_argument('--template',action='store_true');ap.add_argument('--report');args=ap.parse_args()
 try:report=validate(args.pptx,args.template)
 except Exception as e:report={'passed':False,'error':str(e)}
 out=json.dumps(report,ensure_ascii=False,indent=2)
 if args.report:Path(args.report).write_text(out,encoding='utf-8')
 print(out);sys.exit(0 if report['passed'] else 1)
