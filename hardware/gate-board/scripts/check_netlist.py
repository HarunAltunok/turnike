"""KiCad'in dışa aktardığı netlist ile design.py'yi karşılaştırır (şematik doğru üretilmiş mi?)."""
import os
import sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from sexp import parse, find, first  # noqa
import design  # noqa

t = parse(open(sys.argv[1]).read())
got = {}
for net in find(first(t, 'nets'), 'net'):
    name = first(net, 'name')[1]
    nodes = frozenset((first(n, 'ref')[1], first(n, 'pin')[1]) for n in find(net, 'node'))
    nodes = frozenset(x for x in nodes if not x[0].startswith('#'))
    if nodes and not name.startswith('unconnected-'):
        got[nodes] = name
want = {frozenset(v): k for k, v in design.nets().items()}
bad = 0
for nodes, name in want.items():
    if nodes not in got:
        print('EKSİK/FARKLI', name, sorted(nodes)); bad += 1
    elif got[nodes].lstrip('/') != name:
        print('AD FARKLI', name, got[nodes]); bad += 1
for nodes, name in got.items():
    if nodes not in want:
        print('FAZLA', name, sorted(nodes)); bad += 1
print('netlist eşleşmesi:', 'TAMAM' if bad == 0 else f'{bad} fark', f'({len(want)} net)')
sys.exit(1 if bad else 0)
