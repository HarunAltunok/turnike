import sys,copy,os
sys.path.insert(0,os.path.dirname(os.path.abspath(__file__)))
from sexp import *
_CANDIDATES=[os.environ.get('KICAD9_SYMBOL_DIR',''),'/usr/share/kicad/symbols','/Applications/KiCad/KiCad.app/Contents/SharedSupport/symbols','/opt/k9/symbols']
SYMDIR=next((d for d in _CANDIDATES if d and os.path.isfile(os.path.join(d,'Device.kicad_sym'))),'/usr/share/kicad/symbols')
_cache={}
def _lib(lib):
    if lib not in _cache:
        p=os.path.join(SYMDIR,lib+'.kicad_sym')
        if not os.path.exists(p): p=os.path.join(os.path.join(os.path.dirname(os.path.abspath(__file__)),'..','lib'),lib+'.kicad_sym')
        t=parse(open(p).read()); _cache[lib]={s[1]:s for s in find(t,'symbol')}
    return _cache[lib]
def flat(lib_id):
    """Return flattened symbol node named lib_id (Lib:Name)."""
    lib,name=lib_id.split(':',1)
    syms=_lib(lib); s=copy.deepcopy(syms[name])
    ext=first(s,'extends')
    if ext:
        par=flat(lib+':'+ext[1])
        cprops={pp[1]:pp for pp in find(s,'property')}
        props=[cprops.pop(pp[1],pp) for pp in find(par,'property')]+list(cprops.values())
        newn=[Sym('symbol'),lib_id]
        for c in par[2:]:
            if isinstance(c,list) and c[0]=='property': continue
            if isinstance(c,list) and c[0]=='symbol':
                c=copy.deepcopy(c); c[1]=name+c[1][len(ext[1]):] if c[1].startswith(ext[1]) else c[1]
                newn.append(c); continue
            newn.append(c)
        # insert props after header items
        idx=next(i for i,c in enumerate(newn) if isinstance(c,list) and c[0] in ('symbol',))
        newn[idx:idx]=props
        return newn
    s[1]=lib_id
    return s
def pins(lib_id,unit=1):
    s=flat(lib_id); out=[]
    for sub in find(s,'symbol'):
        u=int(sub[1].rsplit('_',2)[-2])
        if u not in (0,unit): continue
        for p in find(sub,'pin'):
            at=first(p,'at')
            hidden = Sym('hide') in p or any(isinstance(c,list) and c and c[0]=='hide' and c[1]=='yes' for c in p)
            out.append(dict(num=first(p,'number')[1],name=first(p,'name')[1],type=str(p[1]),x=float(at[1]),y=float(at[2]),a=float(at[3]) if len(at)>3 else 0.0,len=float(first(p,'length')[1]),hidden=hidden))
    return out
def prop(lib_id,name):
    for p in find(flat(lib_id),'property'):
        if p[1]==name: return p
