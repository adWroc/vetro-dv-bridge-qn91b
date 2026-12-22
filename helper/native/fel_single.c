/* ABI 20: one private USERPTR, reused only after confirmed synchronous
 * QBUF and restoration. The wrapper holds the guard throughout ioctl.
 * Helper requires the exact analyzed Samsung driver hash. */
typedef __UINT8_TYPE__ u8;
typedef __UINT32_TYPE__ u32;
typedef __UINTPTR_TYPE__ uptr;
typedef int (*poll_fn)(void *,u32,int);
typedef void *(*alloc_fn)(u32);
typedef void (*free_fn)(void *);
#define TW(b,o) (*(volatile u32*)((u8*)(b)+(o)))
#define T_MODE 60u
#define T_KIND 220u
#define T_ARG 664u
#define T_ALO 668u
#define T_AHI 672u
#define T_HEADER 676u
#define T_HLO 680u
#define T_HHI 684u
#define T_PROBE 688u
#define T_OFFSET 692u
#define T_ALLOC 696u
#define T_FILLED 700u
#define T_FLAGS 704u
#define T_ORIGINAL 708u
#define T_OUTPUT 712u
#define T_RETURN 716u
#define T_RET_LEN 720u
#define T_RET_USED 724u
#define T_RETURN_SEQ 728u
#define T_COMMIT 732u
#define T_RESTORED 736u
#define T_MAX (4u*1024u*1024u)
#define T_SIZE 8192u
/* Persistent output allocation; only used under the wrapper guard. */
#define T_SINGLE_PIN 6148u
#define T_BUF_PTR 6152u
#define T_BUF_CAP 6156u
#define T_SHORT 784u
#define T_MAX_SEEN 788u
#define T_ALLOC_FAIL 792u
#define T_GROW 796u
#define T_CAP 800u
#define T_REUSE 756u
#define T_FD 760u
#define T_SINGLE_FD 764u
#define T_CACHE_RUN 224u
#define T_HITS 252u
#define T_CACHE_LEN 768u
#define T_CACHE_RLEN 772u
#define T_CACHE_EL 776u
#define T_REQ_EL 780u
#define T_CACHE_RPU 4096u
#define T_CACHE_SEI (T_CACHE_RPU+768u)
#define T_REQ 1024u
#define T_RESP 1808u
static inline void tfence(void){
#ifdef __arm__
    __asm__ volatile("dmb ish" ::: "memory");
#else
    __sync_synchronize();
#endif
}
static inline int fits(u32 p,u32 n,u32 lo,u32 hi){return lo>=4096&&p>=lo&&p<hi&&n<=hi-p;}
static inline int outside(u8 *s,u32 p,u32 n){return (uptr)p>=(uptr)s+T_SIZE||(uptr)p+n<=(uptr)s;}
static inline int aligned(u32 p){return (p&3u)==0;}
static __attribute__((noinline)) void shut(u8*s,u32 why){TW(s,100)=why;TW(s,212)=0;TW(s,216)=0;tfence();TW(s,T_MODE)=0;}
static u32 tbe(const u8*p){return ((u32)p[0]<<24)|((u32)p[1]<<16)|((u32)p[2]<<8)|p[3];}
/* Length is the verified OMX filled length. Annex B uses that exact end,
 * not a post-QBUF capacity snapshot. Validate full structure and one picture. */
static u32 prefix(const u8*p,u32 n){
    if(n<3||p[0]||p[1])return 0;
    if(p[2]==1)return 3;
    return n>=4&&!p[2]&&p[3]==1?4:0;
}
static u32 nextcode(const u8*b,u32 pos,u32 len){
    while(len-pos>=3){if(b[pos+2]>1){pos+=3;continue;}if(prefix(b+pos,len-pos))return pos;pos++;}
    return len;
}
static int hdr10plus(const u8*p,u32 n){
    if(n>4096)return 1;
    for(u32 i=2;i+5<n;i++)if(p[i]==0xb5&&p[i+1]==0&&p[i+2]==0x3c&&p[i+3]==0&&p[i+4]==1&&p[i+5]==4)return 1;
    return 0;
}
static u32 span(const u8*b,u32 p,u32 len,u32 annex,u32 *h){
    if(len-p<6)return 0;
    u32 q=annex?prefix(b+p,len-p):4;
    if(!q||len-p-q<2)return 0;
    *h=p+q;
    u32 n=annex?nextcode(b,*h+2,len)-*h:tbe(b+p);
    return n>=2&&n<=len-*h?q+n:0;
}
typedef struct {u32 rpu,rlen,rpos,first,drop,el,annex;} frame;
static __attribute__((noinline)) int scan(const u8*b,u32 len,frame*f,u32 annex){
    f->rpu=0;f->rlen=0;f->rpos=0;f->first=len;f->drop=0;f->el=0;f->annex=annex;
    u32 pos=0,nals=0,aud=0,base=0,slices=0;
    while(pos<len){
        u32 h,n=span(b,pos,len,annex,&h);if(!n||++nals>512)return 0;
        const u8*p=b+h;u32 body=pos+n-h,t=(p[0]>>1)&63,l=((p[0]&1)<<5)|(p[1]>>3);
        if((p[0]&128)||!(p[1]&7)||(l&&t!=63))return 0;
        if(!annex&&nals==1&&t!=35)return 0;
        if(t==35){if(++aud!=1||nals!=1)return 0;}
        if(t<32){
            if(body<3)return 0;
            if(!base){if(!(p[2]&128))return 0;f->first=pos;}
            base++;if(p[2]&128)slices++;
        }
        if((t==39||t==40)&&hdr10plus(p,body))return 0;
        if(t==62){if(f->rpu||body<12||body>768)return 0;f->rpu=h;f->rlen=body;f->rpos=pos;f->drop+=n;}
        if(t==63){f->el=1;f->drop+=n;}
        pos+=n;
    }
    return base&&slices==1&&f->rpu;
}
static void cp(u8*d,const u8*s,u32 n){for(u32 i=0;i<n;i++)d[i]=s[i];}
static __attribute__((noinline)) int eq(const u8*a,const u8*b,u32 n){for(u32 i=0;i<n;i++)if(a[i]!=b[i])return 0;return 1;}
static __attribute__((noinline)) int rebuild(const u8*b,u32 len,const frame*f,const u8*sei,u32 sl,u8*d){
    if(sl<8||sl>768||f->drop<=sl+4||f->drop>len||
       (sei[0]&129)||((sei[0]>>1)&63)!=39||(sei[1]>>3)||!(sei[1]&7)||!hdr10plus(sei,sl))return 0;
    u32 insert=f->rpos<f->first?f->rpos:f->first,w=0;
    for(u32 p=0;p<len;){
        u32 h,n=span(b,p,len,f->annex,&h);if(!n)return 0;
        u32 t=(b[h]>>1)&63;
        if(p==insert){if(sl+4>T_MAX-w)return 0;d[w]=0;d[w+1]=0;d[w+2]=f->annex?0:(u8)(sl>>8);d[w+3]=f->annex?1:(u8)sl;cp(d+w+4,sei,sl);w+=sl+4;}
        if(t!=62&&t!=63){if(n>T_MAX-w)return 0;cp(d+w,b+p,n);w+=n;}
        p+=n;
    }
    return w==len-f->drop+sl+4?(int)w:0;
}
static __attribute__((noinline)) int verify_header(u8*s,u32*sp,u32*desc,u32 hdr,u32 len,u32 ptr){
    if(!aligned(hdr)||!fits(hdr,0x44,TW(s,T_HLO),TW(s,T_HHI))||!outside(s,hdr,0x44))return 0;
    u32 *omx=(u32*)(uptr)hdr;
    u32 alloc=TW(omx,12),filled=TW(omx,16),off=TW(omx,20),flags=TW(omx,64);
    TW(s,T_OFFSET)=off;TW(s,T_ALLOC)=alloc;TW(s,T_FILLED)=filled;TW(s,T_FLAGS)=flags;
    return TW(omx,0)>=0x44&&TW(omx,0)<=4096&&TW(omx,8)==ptr&&filled==len&&off==0&&alloc>=len&&!(flags&0x81u)&&
        TW(sp,0x1c)==len&&TW(sp,0x20)==ptr&&TW(desc,0x34)==ptr&&TW(desc,0x38)==len&&TW(desc,8)==0;
}
__attribute__((section(".text.entry"),used,noinline))
u32 qn91b_trial(u8*s,u32*desc,u32*sp,poll_fn poll,alloc_fn alloc,free_fn release){
    if(!TW(s,8)||TW(s,64)!=0x43504c4eu)return 0;
    u32 kind=TW(s,T_KIND);
    if(!sp||!desc)return 0;
    if(TW(s,T_MODE)!=1)return 0;
    if((uptr)desc!=(uptr)sp+0x58||TW(desc,4)!=2||TW(desc,0x30)!=2||TW(desc,8)!=0){shut(s,10);return 0;}
    u32 arg=TW(sp,0x18),seq=TW(s,12);
    if(!aligned(arg)||!fits(arg,0x48,TW(s,T_ALO),TW(s,T_AHI))||!outside(s,arg,0x48)){shut(s,11);return 0;}
    u32 hdr=TW((u32*)(uptr)arg,0x44);
    if(TW(s,T_KIND)==1){TW(s,T_HEADER)=hdr;tfence();TW(s,T_PROBE)=seq;shut(s,1);return 0;}
    u32 writes=TW(s,88),budget=TW(s,216);
    if(kind!=4||budget||writes==0xffffffffu||!seq){shut(s,12);return 0;}
    if(!writes&&TW(s,T_SINGLE_PIN)!=0&&TW(s,T_SINGLE_PIN)!=2){shut(s,22);return 0;}
    if(writes&&(TW(s,T_RETURN_SEQ)!=TW(s,T_COMMIT)||TW(s,T_RETURN)!=0||
        TW(s,T_RET_LEN)!=TW(s,T_OUTPUT)||TW(s,T_RET_USED)!=0||TW(s,T_RESTORED)!=1||TW(s,T_FD)!=TW(s,T_SINGLE_FD))){shut(s,23);return 0;}
    TW(s,96)++;
    u32 ptr=TW(desc,0x34),len=TW(desc,0x38);
    if(len>TW(s,T_MAX_SEEN))TW(s,T_MAX_SEEN)=len;
    if(len<16||len>T_MAX){TW(s,T_CACHE_RUN)=0;TW(s,len<16?T_SHORT:176)++;return 0;}
    if(!fits(ptr,len,TW(s,76),TW(s,80))||!outside(s,ptr,len)){shut(s,13);return 0;}
    if(!verify_header(s,sp,desc,hdr,len,ptr)){shut(s,14);return 0;}
    u8 *buf=(u8*)(uptr)ptr;frame f;
    /* Try the length walk first (requires leading AUD) to avoid confusing a
     * length prefix with a three-byte start code. Unknown/HDR/partial data
     * are pass-through and invalidate the scene cache. */
    if(!scan(buf,len,&f,0)&&(!prefix(buf,len)||!scan(buf,len,&f,1))){
        TW(s,T_CACHE_RUN)=0;TW(s,136)++;return 0;
    }
    TW(s,132)++;TW(s,232)=f.annex;TW(s,f.annex?236:240)++;
    if(f.el)TW(s,144)++;
    u32 rl=f.rlen,r=f.rpu,sl=TW(s,T_CACHE_LEN),run=TW(s,T_CACHE_RUN);
    int hit=run&&run<17&&sl>=8&&sl<=768&&TW(s,T_CACHE_RLEN)==rl&&
        TW(s,T_CACHE_EL)==f.el&&eq(buf+r,s+T_CACHE_RPU,rl);
    if(!hit){
        TW(s,T_CACHE_RUN)=0;
        cp(s+T_REQ,buf+r,rl);
        TW(s,T_REQ_EL)=f.el;
        TW(s,188)=rl;TW(s,184)=0;TW(s,192)=0;TW(s,196)=0;TW(s,212)=1;tfence();TW(s,180)=seq;
        for(u32 i=0;i<40&&TW(s,184)!=seq;i++){
            if(!poll||TW(s,T_MODE)!=1||TW(s,8)!=1){shut(s,16);return 0;}
            poll((void*)0,0,1);
        }
        tfence();
        if(TW(s,184)!=seq){TW(s,204)++;TW(s,212)=0;if(++TW(s,228)>=12)shut(s,17);return 0;}
        TW(s,228)=0;TW(s,212)=0;
        sl=TW(s,192);
        if(TW(s,196)!=1||sl<8||sl>768){TW(s,208)++;return 0;}
        cp(s+T_CACHE_RPU,s+T_REQ,rl);cp(s+T_CACHE_SEI,s+T_RESP,sl);
        TW(s,T_CACHE_LEN)=sl;TW(s,T_CACHE_RLEN)=rl;TW(s,T_CACHE_EL)=f.el;
    }
    if(TW(s,T_MODE)!=1||TW(s,8)!=1||TW((u32*)(uptr)arg,0x44)!=hdr||!verify_header(s,sp,desc,hdr,len,ptr)){shut(s,19);return 0;}
    /* Revalidate the actual AU after waiting. A cache entry is usable only
     * for the full identical RPU and same EL presence. */
    if(!scan(buf,len,&f,f.annex)||f.rlen!=rl||f.el!=TW(s,T_CACHE_EL)||!eq(buf+f.rpu,s+T_CACHE_RPU,rl)){shut(s,20);return 0;}
    /* Upstream capacity rule: max(512 KiB, origLen + 3840), grow
     * only when capacity < origLen + 512. Allocate first so OOM leaves
     * the previous valid allocation intact. Prior QBUF is verified above. */
    u32 dstp=TW(s,T_BUF_PTR),cap=TW(s,T_BUF_CAP);
    TW(s,T_CAP)=cap;
    if((!dstp)!=(!cap)||cap>T_MAX+3840u||
       (dstp&&(!aligned(dstp)||dstp>0xffffffffu-cap||!outside(s,dstp,cap)))){shut(s,22);return 0;}
    if(cap<len+512u){
        u32 want=len+3840u;if(want<512u*1024u)want=512u*1024u;
        u32 fresh=alloc&&release?(u32)(uptr)alloc(want):0;
        if(!fresh){TW(s,T_ALLOC_FAIL)++;return 0;}
        if(!aligned(fresh)||fresh<4096||fresh>0xffffffffu-want||!outside(s,fresh,want)||
           !(fresh>=ptr+len||fresh+want<=ptr)||
           (dstp&&!(fresh>=dstp+cap||fresh+want<=dstp))){shut(s,22);return 0;}
        if(dstp)release((void*)(uptr)dstp);
        TW(s,T_BUF_PTR)=dstp=fresh;TW(s,T_BUF_CAP)=cap=want;TW(s,T_CAP)=cap;TW(s,T_GROW)++;
    }
    if(!(dstp>=ptr+len||dstp+cap<=ptr)){shut(s,22);return 0;}
    u8*dst=(u8*)(uptr)dstp;int result=rebuild(buf,len,&f,s+T_CACHE_SEI,sl,dst);
    if(result<=0||(u32)result>=len){TW(s,T_CACHE_RUN)=0;TW(s,156)++;return 0;}
    if(TW(s,T_MODE)!=1||TW(s,8)!=1||TW((u32*)(uptr)arg,0x44)!=hdr||!verify_header(s,sp,desc,hdr,len,ptr)){shut(s,19);return 0;}
    TW(s,T_CACHE_RUN)=hit?run+1:1;
    if(hit)TW(s,T_HITS)++;else TW(s,200)++;
    TW(s,228)=0;
    /* Same slot, but previous QBUF and descriptor restoration have
     * already been checked. The guard remains held until this return. */
    if(writes)TW(s,T_REUSE)++;
    TW(s,T_SINGLE_FD)=TW(s,T_FD);TW(s,T_SINGLE_PIN)=1;
    TW(s,T_ORIGINAL)=len;TW(s,T_OUTPUT)=(u32)result;TW(s,T_RESTORED)=0;
    TW(s,212)=0;
    tfence();TW(desc,0x34)=(u32)(uptr)dst;TW(desc,0x38)=(u32)result;
    tfence();TW(s,88)=writes+1;TW(s,T_COMMIT)=seq;tfence();
    return 2;
}
