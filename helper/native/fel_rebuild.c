/* QN91B experiment: rebuild only private, distinct arrays in the helper.
 * No external address, ioctl, metadata conversion or process memory API.
 * Complete length-4-be snapshots only; SEI supplied by validated parser. */
typedef __UINT8_TYPE__ u8;
typedef __UINT32_TYPE__ u32;
typedef __UINTPTR_TYPE__ uptr;
#define MAX (4u*1024u*1024u)
#define EXPORT __attribute__((visibility("default")))
static u32 be(const u8 *p){return ((u32)p[0]<<24)|((u32)p[1]<<16)|((u32)p[2]<<8)|p[3];}
static void put(u8 *p,u32 n){p[0]=(u8)(n>>24);p[1]=(u8)(n>>16);p[2]=(u8)(n>>8);p[3]=(u8)n;}
static u32 typ(const u8 *p){return (p[0]>>1)&63u;}
static u32 layer(const u8 *p){return ((p[0]&1u)<<5)|(p[1]>>3);}
static int valid(const u8 *p){return !(p[0]&128u)&&(p[1]&7u);}
static int disjoint(const void *a,u32 an,const void *b,u32 bn){
    uptr x=(uptr)a,y=(uptr)b;return x<=y?y-x>=an:x-y>=bn;
}
static void copy(u8 *d,const u8 *s,u32 n){
    /* Optimizer may vectorize independently; no unaligned typed reads. */
    for(u32 i=0;i<n;i++)d[i]=s[i];
}
static int hdr(const u8 *p,u32 n){
    if(n>4096)return 1;
    for(u32 i=2;i+5<n;i++)if(p[i]==0xb5&&p[i+1]==0&&p[i+2]==0x3c&&p[i+3]==0&&p[i+4]==1&&p[i+5]==4)return 1;
    return 0;
}
EXPORT u32 qn91b_fel_abi(void){return 1;}
EXPORT __attribute__((section(".text.entry"),used,noinline)) int qn91b_fel_rebuild(const u8 *src,u32 len,const u8 *sei,u32 sl,u8 *dst,u32 cap){
    if(!src||!sei||!dst||len<8||len>MAX||cap>MAX||sl<8||sl>768||
       !disjoint(src,len,dst,cap)||!disjoint(sei,sl,dst,cap)||
       !valid(sei)||typ(sei)!=39||layer(sei)||!hdr(sei,sl))return -1;
    u32 pos=0,nals=0,aud=0,base=0,slices=0,el=0,rpu=0,drop=0,first=len,rpos=len;
    /* Validate completely before writing any output. */
    while(pos<len){
        if(len-pos<6||++nals>512)return -2;
        u32 n=be(src+pos);if(n<2||n>len-pos-4)return -2;
        const u8 *p=src+pos+4;if(!valid(p))return -2;
        u32 t=typ(p),l=layer(p);
        if(nals==1&&(t!=35||l))return -3;
        if(l&&t!=63)return -3;
        if(t==35){if(++aud!=1)return -3;}
        if(t<32){
            if(n<3)return -2;
            if(!base){if(!(p[2]&128))return -3;first=pos;}
            base++;if(p[2]&128)slices++;
        }
        if(t==39&&hdr(p,n))return -3;
        if(t==62){if(n<12||n>768||++rpu!=1)return -3;rpos=pos;drop+=n+4;}
        if(t==63){el++;drop+=n+4;}
        pos+=4+n;
    }
    if(aud!=1||!base||slices!=1||rpu!=1||!el||drop<=sl+4||drop>len)return -3;
    u32 expected=len-drop+sl+4;if(expected>cap)return -4;
    u32 insert=rpos<first?rpos:first,w=0;
    for(pos=0;pos<len;){
        u32 n=be(src+pos)+4,t=typ(src+pos+4);
        if(pos==insert){put(dst+w,sl);copy(dst+w+4,sei,sl);w+=sl+4;}
        if(t!=62&&t!=63){copy(dst+w,src+pos,n);w+=n;}
        pos+=n;
    }
    return w==expected?(int)w:-5;
}
