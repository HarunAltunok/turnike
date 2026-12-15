import re
TOK=re.compile(r'\s*(\(|\)|"(?:\\.|[^"\\])*"|[^\s()"]+)')
class Sym(str): pass
def parse(text):
    stack=[[]]; pos=0; n=len(text)
    for m in TOK.finditer(text):
        t=m.group(1)
        if t=='(': stack.append([])
        elif t==')':
            x=stack.pop(); stack[-1].append(x)
        elif t[0]=='"': stack[-1].append(t[1:-1].encode().decode('unicode_escape') if '\\' in t else t[1:-1])
        else: stack[-1].append(Sym(t))
    return stack[0][0]
def find(node,name):
    return [c for c in node if isinstance(c,list) and c and c[0]==name]
def first(node,name):
    r=find(node,name); return r[0] if r else None
def q(s): return '"'+str(s).replace('\\','\\\\').replace('"','\\"').replace('\n','\\n')+'"'
def dump(node,ind=0):
    if isinstance(node,list):
        simple=all(not isinstance(c,list) for c in node)
        if simple or len(str(node))<80 and sum(isinstance(c,list) for c in node)<=2 and all(not any(isinstance(cc,list) for cc in c) for c in node if isinstance(c,list)):
            return '('+' '.join(dump(c) for c in node)+')'
        out='('+' '.join(dump(c) for c in node if not isinstance(c,list))
        for c in node:
            if isinstance(c,list): out+='\n'+'  '*(ind+1)+dump(c,ind+1)
        return out+'\n'+'  '*ind+')'
    if isinstance(node,Sym): return str(node)
    if isinstance(node,str): return q(node)
    if isinstance(node,float): return ('%.4f'%node).rstrip('0').rstrip('.') if node!=int(node) else str(int(node))
    return str(node)
