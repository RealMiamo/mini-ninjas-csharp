import sys, re, html
t = sys.stdin.read()
m = re.search(r'<pre id="RESULT">(.*?)</pre>', t, re.S)
if m:
    print(html.unescape(m.group(1)))
else:
    print('!!! NO RESULT BLOCK (dom len=%d) - the page died before the harness ran' % len(t))
