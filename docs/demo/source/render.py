import cv2,numpy as np,subprocess,sys,os
W,H,F=1920,1080,30;X,Y,IW,IH=229,88,1461,822
P=lambda k:cv2.imread(f"plates/{k}.png");I=lambda k:cv2.imread(f"../captures/{k}.png")
cv2.setNumThreads(1);cache={}
def g(f,k):
    if (f,k) not in cache:cache[f,k]=f(k)
    return cache[f,k]
WI=(0,0,1461);AB=(0,36,930);AN=(0,0,930);ER=(270,130,950);OR=(0,66,930)
# plate,img,dur,cam,cursor target(img coords),click time
S=[("title",None,3.6,None,None,None),("manifest",None,7.5,None,None,None),
("a0","adm_off",5.5,AB,None,None),
("u0","list",3.0,AN,(124,207),2.6),("u0","ord_off",4.2,OR,None,None),
("a1","adm_off",2.6,AB,(465,340),2.3),("a1","adm_dd1",1.5,AB,(282,420),1.2),("a1","adm_on_uns",1.7,AB,(157,73),1.4),("a1","adm_on",2.2,AB,None,None),
("u1","list",2.0,AN,(124,207),1.7),("u1","ord_v1",4.6,OR,None,None),
("a2","adm_on",3.4,AB,(384,395),3.0),("a2e","adm_err",5.0,ER,(885,502),4.6),
("a3","adm_look",3.0,AN,(324,451),2.6),("a3","adm_v2",3.6,AN,None,None),
("u2","list",2.0,AN,(124,207),1.7),("u2","ord_v2",4.6,OR,None,None),
("pg2",None,7.0,None,None,None),
("a4","adm_v2",3.2,AN,(465,303),2.8),("a4","adm_dd2",1.5,AN,(282,347),1.2),("a4","adm_off2",3.0,AN,None,None),
("u3","list",2.0,AN,(124,207),1.7),("u3","ord_off2",4.4,OR,None,None),
("pg0",None,5.0,None,None,None),("end",None,5.0,None,None,None)]
st=np.cumsum([0]+[round(s[2]*F) for s in S]);N=int(st[-1])
ez=lambda u:(lambda u:u*u*(3-2*u))(min(1,max(0,u)))
def app(i):return S[i][0][0] if S[i][1] else None
def cam(i,t):
    c=S[i][3]
    if i and app(i-1)==app(i):p=S[i-1][3];u=ez(t/.8) # same app: glide
    else:p=WI;u=ez((t-.35)/.9)
    return [a+(b-a)*u for a,b in zip(p,c)]
def scr(i,t,pt):x,y,w=cam(i,t);k=IW/w;return ((pt[0]-x)*k+X,(pt[1]-y)*k+Y)
def base(i,t):
    f=g(P,S[i][0]).copy()
    if S[i][1]:
        x,y,w=cam(i,t);k=IW/w
        im=g(I,S[i][1])
        f[Y:Y+IH,X:X+IW]=im if k<1.0005 else cv2.warpAffine(im,np.float32([[k,0,-x*k],[0,k,-y*k]]),(IW,IH),flags=cv2.INTER_CUBIC,borderMode=cv2.BORDER_REPLICATE)
    return f
C=np.array([(0,0),(0,17),(4,13.4),(6.6,19.6),(9.3,18.5),(6.7,12.4),(12,12)],float)*2.5
def cur(f,p,press):
    q=np.round((C*(0.9 if press else 1)+p)*16).astype(np.int32)
    cv2.fillPoly(f,[q],(255,255,255),cv2.LINE_AA,4);cv2.polylines(f,[q],True,(25,25,25),3,cv2.LINE_AA,4)
def cpos(i,t):
    if not S[i][4]:
        if i and app(i-1)==app(i) and S[i-1][4] and t<1.2:return scr(i,t,S[i-1][4])
        return None
    b=scr(i,t,S[i][4]);a=scr(i,t,S[i-1][4]) if i and app(i-1)==app(i) and S[i-1][4] else (1250,820)
    c=S[i][5];u=ez((t-max(.1,c-1.15))/ (c-.2-max(.1,c-1.15)));return (a[0]+(b[0]-a[0])*u,a[1]+(b[1]-a[1])*u)
def frame(n):
    i=int(np.searchsorted(st,n,'right')-1);t=(n-st[i])/F;f=base(i,t)
    if i:
        same=app(i) and app(i-1)==app(i);d=5 if same else 9;k=n-st[i]
        if k<d:
            u=(k+1)/(d+1);f=cv2.addWeighted(base(i-1,S[i-1][2]),1-u,f,u,0)
    else:
        if n<12:f=cv2.addWeighted(f,n/12,np.full_like(f,(47,34,19)),1-n/12,0)
    if S[i][1]:
        p=cpos(i,t);c=S[i][5]
        if p:
            if c and 0<=t-c<.4:
                v=(t-c)/.4;o=f.copy();cv2.circle(o,(int(p[0]),int(p[1])),int(12+44*v),(61,140,242),6,cv2.LINE_AA);f=cv2.addWeighted(o,1-v,f,v,0)
            cur(f,p,bool(c and 0<=t-c<.15))
    return f
if __name__=="__main__":
    if sys.argv[1]=="still":
        for a in sys.argv[2:]:
            i,t=a.split(":");cv2.imwrite(f"st_{i}.jpg",frame(int(st[int(i)]+float(t)*F)))
        print(N/F)
    else:
        w=int(sys.argv[1])
        for i in range(len(S)):
            if i%2!=w:continue
            o=f"seg/{i:02d}.mp4";t=o[:-4]+".tmp.mp4"
            p=subprocess.Popen(["ffmpeg","-v","error","-y","-f","rawvideo","-pix_fmt","rgb24","-s","1920x1080","-r","30","-i","-","-vf","scale=out_color_matrix=bt709:out_range=tv","-c:v","libx264","-crf","17","-preset","veryfast","-tune","animation","-pix_fmt","yuv420p","-colorspace","bt709","-color_primaries","bt709","-color_trc","bt709","-threads","1",t],stdin=subprocess.PIPE)
            for n in range(int(st[i]),int(st[i+1])):p.stdin.write(cv2.cvtColor(frame(n),cv2.COLOR_BGR2RGB).tobytes())
            p.stdin.close()
            if p.wait():sys.exit(1)
            os.rename(t,o)
