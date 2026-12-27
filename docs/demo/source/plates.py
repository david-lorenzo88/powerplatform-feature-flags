import json,base64,html
from playwright.sync_api import sync_playwright
b=lambda n:"data:image/png;base64,"+base64.b64encode(open(f"../captures/{n}.png","rb").read()).decode()
CAP={ # who,title,sub
"a0":("admin","Both versions are deployed. The feature is off.","The flag is a record in Dataverse. Only the two settings at the top can be edited here."),
"u0":("user","Users still see the form they had before.","The new forms are already in this environment, but nobody can see them."),
"a1":("admin","An administrator turns the feature on.","One dropdown and Save. No import, no pipeline, no publish."),
"u1":("user","The same record now opens with version 1.","An open browser tab can keep the old answer for up to 5 minutes."),
"a2":("admin","What if somebody clears the version?","A plug-in checks every change to a flag."),
"a2e":("admin","The save is blocked.","A feature cannot be on without an active version."),
"a3":("admin","Then move it to version 2.","Version 1 stays deployed, so going back is the same two clicks."),
"u2":("user","The same record opens with version 2.","Only the form changed. The data is the same."),
"a4":("admin","Something is wrong in version 2? Turn it off.","The rollback is a setting, not a new deployment."),
"u3":("user","Users are back on the original form.","The solution in the environment is still the same one."),
}
WHO={"admin":("Administrator","Feature Flags app","#F2B33D"),"user":("User","Sample app","#5CCFBB")}
CSS="""*{box-sizing:border-box;margin:0}body{width:1920px;height:1080px;background:#13222F;color:#fff;font-family:Inter;position:relative;overflow:hidden}
.bar{position:absolute;left:229px;top:36px;width:1461px;height:52px;background:#22384A;border-radius:12px 12px 0 0;display:flex;align-items:center;padding:0 20px;gap:14px;font-size:24px;color:#C6D3DD}
.pill{font-weight:700;color:#13222F;border-radius:6px;padding:4px 14px;font-size:24px}
.img{position:absolute;left:229px;top:88px;width:1461px;height:822px;background:#fff}
.cap{position:absolute;left:229px;top:930px;width:1461px}.cap h1{font-size:46px;line-height:56px;font-weight:700;letter-spacing:-.6px}.cap p{font-size:29px;line-height:40px;color:#B9C8D3;margin-top:6px}
.full{position:absolute;left:229px;width:1461px}pre{font-family:'DejaVu Sans Mono';font-size:28px;line-height:44px;color:#D5E0E8}
.card{background:#1C3040;border-radius:12px;padding:32px 40px}b.y{color:#F2B33D;font-weight:400}b.t{color:#5CCFBB;font-weight:400}
.strip{background:#fff;border-radius:12px;width:1461px;height:190px;background-size:1461px auto;background-position:0 -36px}"""
def shot(c):
    w,t,s=CAP[c];n,a,k=WHO[w]
    return f'<div class=bar><span class=pill style="background:{k}">{n}</span>{a}</div><div class=img></div><div class=cap><h1>{t}</h1><p>{s}</p></div>'
fx=html.escape('Set(OrderForm, Environment.pdw_GetFeature({FeatureKey: "sample.order-form"}))')
P={k:shot(k) for k in CAP}
P["title"]='''<div class=full style="top:350px"><div style="font-size:150px;font-weight:800;letter-spacing:-6px;line-height:160px">Ship It Dark</div>
<div style="font-size:54px;margin-top:20px;color:#5CCFBB;font-weight:600">Feature flags for Power Platform</div><div style="font-size:32px;margin-top:70px;color:#B9C8D3">A working prototype, shown in a Dataverse environment</div></div>'''
man='''{
  "schema": 1,
  "module": { "key": "sample", "name": "Sample", "solution": "PdwFeatureFlagsSample" },
  "features": [
    {
      "key": <b class=t>"sample.order-form"</b>,
      "name": "Order form",
      "default": { <b class=y>"enabled": false</b>, "version": 1 },
      "versions": [ <b class=t>{ "number": 1 }, { "number": 2 }</b> ],
      "requires": []
    }
  ]
}'''
P["manifest"]=f'<div class=full style="top:110px"><div style="font-size:30px;color:#B9C8D3;margin-bottom:22px">sample.manifest.js, a web resource inside the solution</div><div class=card style="padding:44px"><pre style="font-size:26px">{man}</pre></div></div><div class=cap style="top:900px"><h1>A feature starts as a few lines in the solution.</h1><p>Two versions, off by default. After import, a sync creates the flag in each environment.</p></div>'
def page(strip,t,s): return f'<div class=full style="top:120px"><div style="font-size:30px;color:#B9C8D3;margin-bottom:22px">The code in a canvas custom page</div><div class=card><pre>{fx}</pre></div><div style="font-size:30px;color:#B9C8D3;margin:70px 0 22px">What the page shows (close-up)</div><div class=strip style="background-image:url({b(strip)})"></div></div><div class=cap><h1>{t}</h1><p>{s}</p></div>'
P["pg2"]=page("strip_v2","A custom page gets the same answer.","Plug-ins and cloud flows call the same Custom API, pdw_GetFeature.")
P["pg0"]=page("strip_off","The custom page switches off too.","One flag, one answer, and the reason for it.")
P["end"]='''<div class=full style="top:300px"><div style="font-size:92px;font-weight:800;letter-spacing:-3px;line-height:108px">Deploy when it is ready.<br>Release when you decide.</div>
<div style="font-size:36px;margin-top:80px;color:#5CCFBB;font-weight:600">github.com/david-lorenzo88/powerplatform-feature-flags</div><div style="font-size:30px;margin-top:18px;color:#B9C8D3">Prototype, open source under the MIT licence. David Lorenzo López</div></div>'''
with sync_playwright() as p:
    br=p.chromium.launch(channel="chrome");pg=br.new_page(viewport=dict(width=1920,height=1080))
    for k,v in P.items():
        pg.set_content(f"<meta charset=utf8><style>{CSS}</style>{v}");pg.wait_for_timeout(80);pg.screenshot(path=f"plates/{k}.png")
