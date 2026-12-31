(()=>{
// A tilted gas giant. Shade the visible hemisphere, then composite its rings.
const sky=document.querySelector('canvas')
if(sky){
const w=1200,h=1540,c=sky.getContext('2d')
sky.width=w;sky.height=h
const image=c.createImageData(w,h),p=image.data,{sin,cos,sqrt,exp,abs,pow,max,min}=Math
let seed=194
function rand(){seed=seed*16807%2147483647;return seed/2147483647}
const noise=Array.from({length:65536},rand)
function n(x,y){
 x+=8192;y+=8192
 let u=x|0,v=y|0,a=x-u,b=y-v
 a*=a*(3-2*a);b*=b*(3-2*b)
 const g=(i,j)=>noise[(i+j*211)&65535]
 return (1-b)*((1-a)*g(u,v)+a*g(u+1,v))+b*((1-a)*g(u,v+1)+a*g(u+1,v+1))
}
for(let j=0,k=0;j<h;j++)for(let i=0;i<w;i++,k+=4){
 const dx=(i-633)/418,dy=(j-789)/418,x=.88*dx-.475*dy,y=.475*dx+.88*dy,
 r=sqrt(x*x+y*y),z=sqrt(max(0,1-r*r)),u=rand()-.5
 let glow=exp(-abs(r-1)*3.9)*max(0,.35-y*.6-x*.32)
 let a=4+glow*22,b=9+glow*68,d=24+glow*199
 if(r<1){
  const sun=max(0,-.7*x-.67*y-.25*z),rim=pow(1-z,3)*max(0,.22-x*.66-y*.6)
  let t=y-.16*z
  t+=.028*n(x*7,t*20)+.012*n(x*17,t*50)+.006*n(x*70,t*150)
  let f=.42*n(x*2,t*48)+.22*n(x*6,t*112)+.14*n(x*9,t*224)+.1*n(x*22,t*380)+.12*n(x*67,t*670)
  let l=pow(sun,.65)*(.6+f*.9)
  a=3+l*(7+100*sun**4)+rim*185;b=7+l*(48+134*sun**2)+rim*205;d=18+225*l+rim*200
 }else{
  let l=exp(-(r-1)*55)*max(0,.2-y*.66-x*.6)
  a+=l*130;b+=l*155;d+=l*170
  if(rand()>.997){let s=rand()**3*155;a+=s;b+=s;d+=s}
 }
 const q=sqrt(x*x+y*y/.0256)
 if((r>=1||y>0)&&q>1.17&&q<2.8){
  let f=(.4+rand()*.45+.17*sin(q*294)+.09*sin(q*709))*(.45+.32*cos(q*41)+.22*sin(q*14))
  f*=exp(-abs(q-1.6)*2.6)
  if(q>1.69&&q<1.73)f*=.08
  if(abs(q-1.466)<.006||abs(q-2.27)<.004)f+=.62
  f*=max(.05,min(1,.83-x*.59))
  a+=f*194;b+=f*228;d+=f*315
 }
 p[k]=a+u*7;p[k+1]=b+u*7;p[k+2]=d+u*7;p[k+3]=255
}
c.putImageData(image,0,0)
}

})()
