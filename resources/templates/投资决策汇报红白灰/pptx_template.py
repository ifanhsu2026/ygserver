#!/usr/bin/env python3
"""Inspect/fill the approved PPTX using Python's standard library. Never execute input code.
apply INPUT.pptx PATCH.json OUTPUT.pptx; inspect INPUT.pptx
Patches: {"slides":[{"slide":1,"texts":{"SHAPE_ID":"text"},
"tables":{"SHAPE_ID":[{"row":0,"column":0,"text":"value"}]},
"charts":{"SHAPE_ID":{"categories":["T"],"series":[{"name":"收入","values":[1]}]}},
"notes":"本页来源及口径"}]}. Charts require a complete literal replacement, not formulas.
Does not render, calculate finance, rearrange slides, or prove visual fit.
"""
import argparse,copy,io,json,math,posixpath,re,sys,zipfile
import xml.etree.ElementTree as E
from pathlib import Path
N={'a':'http://schemas.openxmlformats.org/drawingml/2006/main','p':'http://schemas.openxmlformats.org/presentationml/2006/main','c':'http://schemas.openxmlformats.org/drawingml/2006/chart','r':'http://schemas.openxmlformats.org/officeDocument/2006/relationships','s':'http://schemas.openxmlformats.org/spreadsheetml/2006/main'}
for k,v in N.items():E.register_namespace(k,v)
R='http://schemas.openxmlformats.org/package/2006/relationships'
def tag(k,n):return '{'+N[k]+'}'+n
def xml(b):return E.fromstring(b)
def dump(el):return E.tostring(el,encoding='utf-8',xml_declaration=True)
def rels(parts,part):
 rp=posixpath.join(posixpath.dirname(part),'_rels',posixpath.basename(part)+'.rels')
 return {e.get('Id'):posixpath.normpath(posixpath.join(posixpath.dirname(part),e.get('Target'))) for e in xml(parts[rp]) if e.get('TargetMode')!='External'} if rp in parts else {}
def slideparts(parts):
 root=xml(parts['ppt/presentation.xml']);rs=rels(parts,'ppt/presentation.xml')
 return [rs[e.get(tag('r','id'))] for e in root.findall('p:sldIdLst/p:sldId',N)]
def objects(root):
 out={}
 for obj in root.findall('p:cSld/p:spTree/*',N):
  nv=obj.find('.//p:cNvPr',N)
  if nv is not None:out[nv.get('id')]=obj
 return out
def text(el):return '\n'.join(''.join(t.text or '' for t in pa.findall('.//a:t',N)) for pa in el.findall('.//a:p',N))
def settext(body,value):
 if body is None:raise ValueError('object has no text body')
 if not isinstance(value,str):raise ValueError('text must be a string')
 old=body.find('a:p',N);pp=old.find('a:pPr',N) if old is not None else None;rp=old.find('a:r/a:rPr',N) if old is not None else None
 for pa in list(body.findall('a:p',N)):body.remove(pa)
 for line in value.split('\n'):
  pa=E.SubElement(body,tag('a','p'))
  if pp is not None:pa.append(copy.deepcopy(pp))
  rr=E.SubElement(pa,tag('a','r'))
  if rp is not None:rr.append(copy.deepcopy(rp))
  E.SubElement(rr,tag('a','t')).text=line

def col(n):
 s=''
 while n:n,r=divmod(n-1,26);s=chr(65+r)+s
 return s

def fillchart(parts,part,data):
 root=xml(parts[part]);ss=root.findall('.//c:ser',N);cats=data['categories'];series=data['series']
 if not cats or len(series)!=len(ss):raise ValueError('provide nonempty categories and the original series count')
 if any(not isinstance(v,str) for v in cats):raise ValueError('category labels must be strings')
 for se in series:
  if not isinstance(se['name'],str) or len(se['values'])!=len(cats):raise ValueError('series label/length mismatch')
  if any(type(v) not in (int,float) or not math.isfinite(v) for v in se['values']):raise ValueError('values must be finite numbers; no formulas')
 external=root.find('c:externalData',N)
 if external is None:raise ValueError('chart lacks an embedded workbook')
 wbpart=rels(parts,part)[external.get(tag('r','id'))]
 with zipfile.ZipFile(io.BytesIO(parts[wbpart])) as z:wb={n:z.read(n) for n in z.namelist()}
 # Template workbooks have only literal cells. Never silently replace a formula model.
 if any(xml(v).find('.//s:f',N) is not None for n,v in wb.items() if n.startswith('xl/worksheets/') and n.endswith('.xml')):raise ValueError('formula workbook: use a spreadsheet-aware editor')
 sheet=xml(wb['xl/worksheets/sheet1.xml']);sd=sheet.find('s:sheetData',N);sd.clear()
 rows=[['类别']+[s['name'] for s in series]]+[[c]+[s['values'][i] for s in series] for i,c in enumerate(cats)]
 for ri,row in enumerate(rows,1):
  rr=E.SubElement(sd,tag('s','row'),{'r':str(ri)})
  for ci,v in enumerate(row,1):
   ce=E.SubElement(rr,tag('s','c'),{'r':col(ci)+str(ri)})
   if isinstance(v,str):ce.set('t','inlineStr');E.SubElement(E.SubElement(ce,tag('s','is')),tag('s','t')).text=v
   else:E.SubElement(ce,tag('s','v')).text=str(v)
 dim=sheet.find('s:dimension',N)
 if dim is not None:dim.set('ref','A1:'+col(len(series)+1)+str(len(rows)))
 wb['xl/worksheets/sheet1.xml']=dump(sheet)
 buf=io.BytesIO()
 with zipfile.ZipFile(buf,'w',zipfile.ZIP_DEFLATED) as z:
  for n,v in wb.items():z.writestr(n,v)
 parts[wbpart]=buf.getvalue()
 for j,(se,values) in enumerate(zip(ss,series),2):
  refs=[(se.find('c:tx/c:strRef',N),[values['name']],f'Sheet1!${col(j)}$1',False),(se.find('c:cat/c:strRef',N),cats,f'Sheet1!$A$2:$A${len(cats)+1}',False),(se.find('c:val/c:numRef',N),values['values'],f'Sheet1!${col(j)}$2:${col(j)}${len(cats)+1}',True)]
  for ref,vals,formula,numeric in refs:
   if ref is None:raise ValueError('unsupported chart cache structure')
   ref.clear();E.SubElement(ref,tag('c','f')).text=formula
   cache=E.SubElement(ref,tag('c','numCache' if numeric else 'strCache'))
   if numeric:E.SubElement(cache,tag('c','formatCode')).text='General'
   E.SubElement(cache,tag('c','ptCount'),{'val':str(len(vals))})
   for i,v in enumerate(vals):E.SubElement(E.SubElement(cache,tag('c','pt'),{'idx':str(i)}),tag('c','v')).text=str(v)
 parts[part]=dump(root)

def inspect(parts):
 out=[]
 for i,part in enumerate(slideparts(parts),1):
  root=xml(parts[part]);rs=rels(parts,part);oo=[]
  for ident,obj in objects(root).items():
   item={'shape_id':ident,'text':text(obj)}
   tb=obj.find('.//a:tbl',N);ch=obj.find('.//c:chart',N)
   if tb is not None:item['table']=[[text(ce) for ce in row.findall('a:tc',N)] for row in tb.findall('a:tr',N)]
   if ch is not None:
    cp=rs[ch.get(tag('r','id'))];cr=xml(parts[cp]);item['chart_part']=cp
    item['series']=[{'name':se.findtext('c:tx/c:strRef/c:strCache/c:pt/c:v',default='',namespaces=N),'categories':[e.text for e in se.findall('c:cat/c:strRef/c:strCache/c:pt/c:v',N)],'values':[e.text for e in se.findall('c:val/c:numRef/c:numCache/c:pt/c:v',N)]} for se in cr.findall('.//c:ser',N)]
   if item['text'] or tb is not None or ch is not None:oo.append(item)
  out.append({'slide':i,'objects':oo})
 return {'slides':out}

def apply(parts,patch):
 slides=slideparts(parts);seen=set()
 for edit in patch['slides']:
  n=edit['slide']
  if type(n)!=int or n<1 or n>len(slides) or n in seen:raise ValueError('invalid or duplicate slide index')
  seen.add(n);part=slides[n-1];root=xml(parts[part]);oo=objects(root);rs=rels(parts,part)
  for ident,val in edit.get('texts',{}).items():settext(oo[ident].find('p:txBody',N),val)
  for ident,cells in edit.get('tables',{}).items():
   rows=oo[ident].find('.//a:tbl',N).findall('a:tr',N)
   for ce in cells:
    ri,ci=ce['row'],ce['column']
    if type(ri)!=int or type(ci)!=int or ri<0 or ci<0:raise ValueError('invalid table index')
    settext(rows[ri].findall('a:tc',N)[ci].find('a:txBody',N),ce['text'])
  for ident,data in edit.get('charts',{}).items():
   ch=oo[ident].find('.//c:chart',N);fillchart(parts,rs[ch.get(tag('r','id'))],data)
  if 'notes' in edit:
   np=next((x for x in rs.values() if '/notesSlides/' in x),None)
   if np is None:raise ValueError('slide lacks notes')
   nr=xml(parts[np]);target=next((sh for sh in nr.findall('.//p:sp',N) if (sh.find('.//p:ph',N) is not None and sh.find('.//p:ph',N).get('type')=='body')),None)
   if target is None:raise ValueError('notes body missing')
   settext(target.find('p:txBody',N),edit['notes']);parts[np]=dump(nr)
  parts[part]=dump(root)
 return parts

def main():
 ap=argparse.ArgumentParser(description=__doc__);ap.add_argument('action',choices=['inspect','apply']);ap.add_argument('input');ap.add_argument('patch',nargs='?');ap.add_argument('output',nargs='?');a=ap.parse_args()
 with zipfile.ZipFile(a.input) as z:parts={n:z.read(n) for n in z.namelist()}
 if a.action=='inspect':print(json.dumps(inspect(parts),ensure_ascii=False,indent=2));return
 if not a.patch or not a.output:ap.error('apply requires PATCH.json and OUTPUT.pptx')
 if Path(a.input).resolve()==Path(a.output).resolve():raise ValueError('write a new file; preserve the template')
 if Path(a.output).exists():raise ValueError('output already exists')
 parts=apply(parts,json.loads(Path(a.patch).read_text(encoding='utf-8')))
 buf=io.BytesIO()
 with zipfile.ZipFile(buf,'w',zipfile.ZIP_DEFLATED) as z:
  for n,v in parts.items():z.writestr(n,v)
 Path(a.output).parent.mkdir(parents=True,exist_ok=True)
 with open(a.output,'xb') as f:f.write(buf.getvalue())
 print(json.dumps({'output':str(Path(a.output).resolve()),'slides':len(slideparts(parts))},ensure_ascii=False))
if __name__=='__main__':
 try:main()
 except Exception as e:print('ERROR: '+str(e),file=sys.stderr);sys.exit(1)
