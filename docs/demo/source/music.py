import numpy as np
from scipy.signal import fftconvolve,butter,sosfilt
from scipy.io import wavfile
SR=48000;D=91.1;N=int(D*SR);BAR=86.1/36;B=BAR/4;rng=np.random.default_rng(7)
mix={k:np.zeros((N+SR*4,2)) for k in("pad","arp","bass","lead","drum","fx")}
f=lambda m:440*2**((m-69)/12)
def put(bus,t,s,g=1,pan=0):
    i=int(t*SR);a=(pan+1)*np.pi/4
    if s.ndim==1:s=np.stack([s*np.cos(a),s*np.sin(a)],1)*1.2
    e=min(len(s),len(mix[bus])-i);mix[bus][i:i+e]+=s[:e]*g
def tone(m,d,br,a,r,det=0,ph=None):
    n=int((d+r)*SR);t=np.arange(n)/SR;F=f(m)*2**(det/1200);o=np.zeros(n)
    for h in range(1,25):
        if F*h>9000:break
        o+=np.sin(2*np.pi*F*h*t+rng.uniform(0,6.28))/h*np.exp(-(h-1)/br)
    return o*np.minimum(1,t/a)*np.where(t<d,1,np.exp(-(t-d)/(r/5)))
def pluck(m,d,br):
    n=int(d*SR);t=np.arange(n)/SR;o=np.zeros(n)
    for h in range(1,14):
        if f(m)*h>10000:break
        o+=np.sin(2*np.pi*f(m)*h*t)/h**1.1*np.exp(-t*(3.5+h*9/br))
    return o*np.minimum(1,t/.004)
CH=[(47,[59,62,66,69]),(43,[59,62,67,69]),(50,[57,62,66,69]),(45,[57,61,64,69])] # Bm7 Gadd9 D A
def lv(b): # overall rise
    return np.interp(b,[0,10,14,17.4,17.6,19.5,20,24,28,36],[.30,.42,.55,.62,.42,.45,.6,.8,.9,1.0])
for b in range(36):
    t=b*BAR;r,c=CH[b%4];L=lv(b);br=np.interp(b,[0,14,24,36],[1.6,3,5,8])
    for j,m in enumerate(c+([c[0]+12] if b>=20 else [])):
        for ch,det in((-.8,-7),(.8,7)):put("pad",t,tone(m,BAR,br,.5 if b<20 else .15,1.2,det),.06*L,ch)
    pat=[0,2,1,3,2,1,3,2] if b>=2 else [0,None,2,None,1,None,3,None]
    for i,k in enumerate(pat):
        if k is not None:put("arp",t+i*B/2,pluck(c[k]+12,1.1,br),.17*L,(-.5,.5)[i%2])
    if b>=24:
        for i in range(16):put("arp",t+i*B/4,pluck(c[(i*3)%4]+24,.4,br),.05*L,(.7,-.7)[i%2])
    if b>=10 and not 17<b<20:
        for i in range(8):put("bass",t+i*B/2,tone(r-12 if r>45 else r,B*.38,2.2,.006,.08),.2*L)
    elif b>=5:put("bass",t,tone(r-12 if r>45 else r,BAR*.9,1.3,.1,.3),.16*L)
mel=[(0,78,1.5),(1.5,76,.5),(2,74,2),(4,71,1.5),(5.5,74,.5),(6,76,2),(8,78,1.5),(9.5,81,.5),(10,78,2),(12,76,2),(14,73,2)]
for s,o,g in((14,-12,.07),(24,0,.08),(28,0,.10),(32,0,.12)):
    for bt,m,d in mel:
        if s==14 and bt>=13:continue
        T=s*BAR+bt*B
        for det in(-6,6):put("lead",T,tone(m+o,d*B*.95,3.5,.03,.35,det),g,det/12)
        if s==32:put("lead",T,tone(m+12,d*B*.9,2,.03,.3),.04)
def hp(x,c,k="highpass"):return sosfilt(butter(2,c,k,fs=SR,output="sos"),x)
t=np.arange(int(.38*SR))/SR;kick=np.sin(2*np.pi*(47*t+ 11*(1-np.exp(-t*32))))*np.exp(-t*9)
t=np.arange(int(.3*SR))/SR;clap=hp(rng.normal(size=len(t)),1300)*np.exp(-t*20)*.5+np.sin(2*np.pi*190*t)*np.exp(-t*28)*.4
t=np.arange(int(.09*SR))/SR;hat=hp(rng.normal(size=len(t)),7500)*np.exp(-t*55)
kt=[]
for b in range(14,36):
    if b in(17,18,19) or b==23:continue
    L=lv(b)
    for i in range(4):
        if b>=20 or i%2==0:put("drum",(b*4+i)*B,kick,.62*L);kt.append((b*4+i)*B)
        if b>=20 and i%2:put("drum",(b*4+i)*B,clap,.26*L)
    if b>=20:
        for i in range(16 if b>=28 else 8):
            st=B/4 if b>=28 else B/2;put("drum",b*BAR+i*st,hat,(.16 if i%2 else .09)*L,.25)
for b in(23,27,35): # snare rolls
    for i in range(16):put("drum",b*BAR+i*B/4,clap,.03+.15*(i/15)**2)
def riser(t0,t1,g):
    n=int((t1-t0)*SR);u=np.arange(n)/n;x=rng.normal(size=(n,2));o=np.zeros((n,2))
    for c in range(8):
        w=np.exp(-((u*7-c)**2)*1.2)[:,None];lo=300*1.55**c
        o+=sosfilt(butter(2,[lo,lo*2],"band",fs=SR,output="sos"),x,axis=0)*w
    put("fx",t0,o*u[:,None]**2,g)
riser(12*BAR,14*BAR,.16);riser(21.5*BAR,24*BAR,.35);riser(32*BAR,36*BAR,.45)
n=int(3*SR);tt=np.arange(n)/SR;crash=np.stack([hp(rng.normal(size=n),3500)for _ in"ab"],1)*np.exp(-tt*1.7)[:,None]
for b,g in((14,.05),(24,.12),(28,.13),(36,.17)):put("fx",b*BAR,crash,g)
E=36*BAR # final chord
for m in(38,45,50,57,62,66,69,74,78,81):
    for ch in(-.7,.7):put("pad",E,tone(m,1.6,5,.01,3.2,ch*9),.075,ch)
put("drum",E,kick,.75)
# ducking under the kick
T=np.arange(N+SR*4)/SR;du=np.ones(len(T))
for k in kt:
    i=int(k*SR);n=int(B*.9*SR);du[i:i+n]=np.minimum(du[i:i+n],1-.5*np.exp(-np.arange(n)/SR*9))
for k in("pad","bass","arp"):mix[k]*=du[:,None]
ir=rng.normal(size=(int(2.6*SR),2))*np.exp(-np.arange(int(2.6*SR))/SR*2.6)[:,None];ir=sosfilt(butter(1,[250,6000],"band",fs=SR,output="sos"),ir,axis=0);ir/=np.sqrt((ir**2).sum(0))
dl=int(.75*B*SR);a=mix["arp"];e=a.copy()
for k in range(1,4):e[dl*k:]+=a[:-dl*k,::(-1)**k]*.42**k
mix["arp"]=e
send=mix["pad"]*.35+mix["arp"]*.45+mix["lead"]*.5+mix["fx"]*.2
wet=np.stack([fftconvolve(send[:,c],ir[:,c])[:len(send)]for c in(0,1)],1)
o=sum(mix.values())+wet;o=sosfilt(butter(2,30,"highpass",fs=SR,output="sos"),o,axis=0)[:N]
t=np.arange(N)/SR;o*=(np.minimum(1,t/1.2)*np.clip((D-t)/2.2,0,1)**1.3)[:,None]
print("pre",abs(o).max());o=np.tanh(o/abs(o).max()*1.7)/np.tanh(1.7)
wavfile.write("music.wav",SR,(o*.85*32767).astype(np.int16))
