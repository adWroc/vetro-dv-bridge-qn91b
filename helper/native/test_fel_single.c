#define _GNU_SOURCE
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "fel_single.c"
extern int qn91b_fel_rebuild(const u8*,u32,const u8*,u32,u8*,u32);
static u8 page[T_SIZE] __attribute__((aligned(8))),input[T_MAX] __attribute__((aligned(8))),original[T_MAX],expected[T_MAX];
static u8 slots[2][T_MAX+3840] __attribute__((aligned(8)));
static u32 active_slots,allocations,frees;static int oom;
static u32 stackwords[64],argwords[32],omxwords[32];
static const u8 aud[]={70,1,0x50},vcl[]={2,1,0x80,0x55},el[]={126,1,0x55,0x80},rpu[]={124,1,2,3,4,5,6,7,8,9,10,0x80},
    sei[]={78,1,4,6,0xb5,0,0x3c,0,1,4,0x80};
static u32 len,native_len;static int reply_kind,requests;
static void check(int p,const char *s){if(!p){fprintf(stderr,"pilot: %s\n",s);exit(1);}}
static u32 ptr(const void *p){check((uptr)p<=0xffffffffu,"32-bit address");return (u32)(uptr)p;}
static void *fake_alloc(u32 n){
    if(oom)return NULL;
    check(n<=sizeof(slots[0]),"allocation limit");
    for(unsigned i=0;i<2;i++)if(!(active_slots&(1u<<i))){active_slots|=1u<<i;allocations++;return slots[i];}
    check(0,"no output slot");return NULL;
}
static void fake_free(void*p){
    for(unsigned i=0;i<2;i++)if(p==slots[i]&&(active_slots&(1u<<i))){
        check(TW(page,T_RETURN_SEQ)==TW(page,T_COMMIT)&&TW(page,T_RESTORED)==1,"free after confirmed return");
        active_slots&=~(1u<<i);frees++;return;
    }
    check(0,"invalid free");
}
static u32 add(u32 pos,const u8 *nal,u32 n){input[pos]=(u8)(n>>24);input[pos+1]=(u8)(n>>16);input[pos+2]=(u8)(n>>8);input[pos+3]=(u8)n;memcpy(input+pos+4,nal,n);return pos+4+n;}
static u32 *descriptor(void){return stackwords+0x58/4;}
static void setup(void){
    active_slots=allocations=frees=0;oom=0;memset(page,0,sizeof(page));memset(stackwords,0,sizeof(stackwords));memset(argwords,0,sizeof(argwords));memset(omxwords,0,sizeof(omxwords));memset(input,0xa5,sizeof(input));
    len=add(0,aud,sizeof(aud));len=add(len,vcl,sizeof(vcl));len=add(len,el,sizeof(el));len=add(len,rpu,sizeof(rpu));
    memcpy(original,input,sizeof(input));int n=qn91b_fel_rebuild(input,len,sei,sizeof(sei),expected,T_MAX);check(n>0,"reference");native_len=(u32)n;
    TW(stackwords,0x18)=ptr(argwords);TW(stackwords,0x1c)=len;TW(stackwords,0x20)=ptr(input);
    TW(argwords,0x44)=ptr(omxwords);TW(omxwords,0)=0x48;TW(omxwords,8)=ptr(input);TW(omxwords,12)=len;TW(omxwords,16)=len;
    TW(descriptor(),4)=2;TW(descriptor(),0x30)=2;TW(descriptor(),0x34)=ptr(input);TW(descriptor(),0x38)=len;
    TW(page,8)=1;TW(page,12)=77;TW(page,64)=0x43504c4e;TW(page,T_MODE)=1;TW(page,T_KIND)=4;TW(page,T_FD)=5;
    TW(page,T_ALO)=ptr(argwords);TW(page,T_AHI)=ptr(argwords)+sizeof(argwords);TW(page,T_HLO)=ptr(omxwords);TW(page,T_HHI)=ptr(omxwords)+sizeof(omxwords);
    TW(page,76)=ptr(input);TW(page,80)=ptr(input)+sizeof(input);TW(page,92)=0;TW(page,216)=0;reply_kind=0;requests=0;
}
static int fake_poll(void *p,u32 n,int timeout){(void)p;(void)n;(void)timeout;
    requests++;if(reply_kind==1)return 0;
    if(reply_kind==3)TW(omxwords,20)=1;
    memcpy(page+T_RESP,sei,sizeof(sei));TW(page,192)=sizeof(sei);TW(page,196)=reply_kind==2?0:1;TW(page,184)=TW(page,180);return 0;
}
static u32 (*run)(u8*,u32*,u32*,poll_fn,alloc_fn,free_fn)=qn91b_trial;
static u32 invoke(u8*p,u32*d,u32*sp,poll_fn poll){return run(p,d,sp,poll,fake_alloc,fake_free);}
static void complete(void){
    TW(page,T_RETURN)=0;TW(page,T_RET_LEN)=TW(page,T_OUTPUT);TW(page,T_RET_USED)=0;
    TW(page,T_RESTORED)=1;TW(page,T_RETURN_SEQ)=TW(page,T_COMMIT);
    TW(descriptor(),0x34)=ptr(input);TW(descriptor(),0x38)=len;
    TW(page,12)++;
}
static void large_frame(u32 total){
    u32 p=add(0,aud,sizeof(aud));
    u32 body=total-p-4-4-sizeof(el)-4-sizeof(rpu);
    input[p]=(u8)(body>>24);input[p+1]=(u8)(body>>16);input[p+2]=(u8)(body>>8);input[p+3]=(u8)body;
    memset(input+p+4,0xa5,body);memcpy(input+p+4,vcl,sizeof(vcl));
    len=add(p+4+body,el,sizeof(el));len=add(len,rpu,sizeof(rpu));check(len==total,"large frame size");
    TW(stackwords,0x1c)=len;TW(omxwords,12)=len;TW(omxwords,16)=len;TW(descriptor(),0x38)=len;
    memcpy(original,input,len);int n=qn91b_fel_rebuild(input,len,sei,sizeof(sei),expected,T_MAX);check(n>0,"large reference");native_len=(u32)n;
}
static void unchanged(const char *reason){check(invoke(page,descriptor(),stackwords,fake_poll)==0,reason);check(!memcmp(input,original,len)&&TW(descriptor(),0x38)==len&&TW(page,88)==0,reason);}
#ifdef TEST_FLAT_ARM
#include <sys/mman.h>
#include <unistd.h>
int main(int argc,char **argv){
    check(argc==2,"flat path");FILE *f=fopen(argv[1],"rb");check(f!=NULL,"open");check(fseek(f,0,SEEK_END)==0,"seek");long size=ftell(f);check(size>=128&&size<=2880&&!(size&1),"payload size");rewind(f);
    void *base=mmap(NULL,(size_t)size,PROT_READ|PROT_WRITE,MAP_PRIVATE|MAP_ANONYMOUS,-1,0);check(base!=MAP_FAILED,"mmap");check(fread(base,1,(size_t)size,f)==(size_t)size,"read");fclose(f);
    check(syscall(0x0f0002,base,(u8*)base+size,0)==0,"cache");check(mprotect(base,(size_t)size,PROT_READ|PROT_EXEC)==0,"rx");
    run=(u32(*)(u8*,u32*,u32*,poll_fn,alloc_fn,free_fn))((uptr)base|1u);
#else
int main(void){
#endif
    setup();TW(page,T_KIND)=1;unchanged("probe");check(TW(page,T_PROBE)==77,"probe sequence");
    setup();u32 first=0;
    for(u32 i=0;i<10000;i++){
        TW(page,12)=77+i;
        check(invoke(page,descriptor(),stackwords,fake_poll)==2,"queue");
        check(TW(descriptor(),0x38)==native_len,"length");
        u32 slot=TW(descriptor(),0x34);if(!i)first=slot;else check(slot==first,"reuse");
        check(!memcmp((void*)(uptr)slot,expected,native_len)&&!memcmp(input,original,len),"correct output");
        TW(page,T_RETURN)=0;TW(page,T_RET_LEN)=native_len;TW(page,T_RET_USED)=0;TW(page,T_RESTORED)=1;TW(page,T_RETURN_SEQ)=TW(page,T_COMMIT);
        TW(descriptor(),0x34)=ptr(input);TW(descriptor(),0x38)=len;
    }
    check(allocations==1&&frees==0,"one allocation for 10000 buffers");
    check(TW(page,88)==10000&&TW(page,T_REUSE)==9999&&TW(page,T_MODE)==1&&TW(page,216)==0,"continuous beyond former limit");
    check(requests==589&&TW(page,T_HITS)==9411,"fresh request every 17 identical frames");
    /* A changed RPU must bypass the cache, even if it has the same length.
     * A retained marker of 2 permits a new verified episode. */
    input[len-2]^=1;TW(page,12)++;
    check(invoke(page,descriptor(),stackwords,fake_poll)==2&&requests==590,"changed RPU requests fresh SEI");
    complete();
    /* Retain the output pair across a new episode; reset only header counters. */
    u32 oldptr=TW(page,T_BUF_PTR),oldcap=TW(page,T_BUF_CAP);
    setup();TW(page,T_SINGLE_PIN)=2;TW(page,T_BUF_PTR)=oldptr;TW(page,T_BUF_CAP)=oldcap;
    active_slots=1;allocations=1;
    check(invoke(page,descriptor(),stackwords,fake_poll)==2&&requests==1&&allocations==1&&TW(page,T_BUF_PTR)==oldptr,"verified reuse after rearm");
    setup();check(invoke(page,descriptor(),stackwords,fake_poll)==2&&allocations==1&&TW(page,T_CAP)==512*1024,"minimum allocation");
    complete();large_frame(1024*1024+64);oom=1;
    oldptr=TW(page,T_BUF_PTR);oldcap=TW(page,T_BUF_CAP);
    check(invoke(page,descriptor(),stackwords,fake_poll)==0&&TW(page,T_ALLOC_FAIL)==1&&TW(page,T_BUF_PTR)==oldptr&&TW(page,T_BUF_CAP)==oldcap&&frees==0&&!memcmp(input,original,len),"OOM retains old output");
    oom=0;TW(page,12)++;
    check(invoke(page,descriptor(),stackwords,fake_poll)==2&&allocations==2&&frees==1&&TW(page,T_CAP)==len+3840&&TW(descriptor(),0x38)==native_len&&!memcmp((void*)(uptr)TW(page,T_BUF_PTR),expected,native_len)&&!memcmp(input,original,len),"grow past old 1 MiB cap");
    complete();large_frame(T_MAX);
    check(invoke(page,descriptor(),stackwords,fake_poll)==2&&allocations==3&&frees==2&&TW(page,T_CAP)==T_MAX+3840&&TW(page,T_MAX_SEEN)==T_MAX&&TW(descriptor(),0x38)==native_len&&!memcmp((void*)(uptr)TW(page,T_BUF_PTR),expected,native_len),"4 MiB exact boundary");
    complete();TW(descriptor(),0x38)=T_MAX+1;
    check(invoke(page,descriptor(),stackwords,fake_poll)==0&&TW(page,176)==1&&allocations==3,"above 4 MiB");
    TW(descriptor(),0x38)=15;
    check(invoke(page,descriptor(),stackwords,fake_poll)==0&&TW(page,T_SHORT)==1&&TW(page,176)==1,"short separately counted");
    /* MEL without EL and Annex B with mixed start-code lengths. */
    setup();
    len=add(0,aud,sizeof(aud));len=add(len,vcl,sizeof(vcl));len=add(len,rpu,sizeof(rpu));
    TW(stackwords,0x1c)=len;TW(omxwords,12)=len;TW(omxwords,16)=len;TW(descriptor(),0x38)=len;
    check(invoke(page,descriptor(),stackwords,fake_poll)==2&&TW(page,T_REQ_EL)==0,"no-EL length prefixed");
    setup();
    len=0;const u8*units[]={aud,vcl,el,rpu};const u32 sizes[]={sizeof(aud),sizeof(vcl),sizeof(el),sizeof(rpu)};
    for(u32 j=0;j<4;j++){input[len++]=0;input[len++]=0;if(j%2==0)input[len++]=0;input[len++]=1;memcpy(input+len,units[j],sizes[j]);len+=sizes[j];}
    TW(stackwords,0x1c)=len;TW(omxwords,12)=len;TW(omxwords,16)=len;TW(descriptor(),0x38)=len;
    memcpy(original,input,sizeof(input));
    check(invoke(page,descriptor(),stackwords,fake_poll)==2&&TW(page,232)==1&&TW(page,T_REQ_EL)==1,"Annex B exact OMX length");
    {
        u8*o=(u8*)(uptr)TW(page,T_BUF_PTR);u32 n=TW(descriptor(),0x38);
        check(n==sizeof(aud)+sizeof(vcl)+sizeof(sei)+11&&
          !memcmp(o+4,aud,sizeof(aud))&&!memcmp(o+4+sizeof(aud)+4,sei,sizeof(sei))&&
          !memcmp(o+n-sizeof(vcl),vcl,sizeof(vcl))&&!memcmp(input,original,len),"Annex B expected bytes");
    }
    /* No RPU / existing HDR10+ / unknown length: pass through, no cache. */
    setup();len=add(0,aud,sizeof(aud));len=add(len,vcl,sizeof(vcl));
    TW(stackwords,0x1c)=len;TW(omxwords,16)=len;TW(descriptor(),0x38)=len;memcpy(original,input,sizeof(input));
    unchanged("HDR/SDR pass-through");check(!requests&&TW(page,T_MODE)==1,"no RPU stays armed");
    setup();len=add(0,aud,sizeof(aud));len=add(len,sei,sizeof(sei));len=add(len,vcl,sizeof(vcl));len=add(len,rpu,sizeof(rpu));
    TW(stackwords,0x1c)=len;TW(omxwords,16)=len;TW(descriptor(),0x38)=len;memcpy(original,input,sizeof(input));
    unchanged("existing HDR10+ untouched");check(!requests,"no existing HDR metadata replacement");
    setup();
    /* Oversize is rejected prior to touching any bytes and does not disarm. */
    TW(descriptor(),0x38)=T_MAX+1;
    check(invoke(page,descriptor(),stackwords,fake_poll)==0&&TW(page,176)==1&&TW(page,T_MODE)==1&&requests==0,"oversize pass-through");
    setup();check(invoke(page,descriptor(),stackwords,fake_poll)==2&&requests==1,"cache warm");
    TW(page,T_RETURN)=0;TW(page,T_RET_LEN)=native_len;TW(page,T_RET_USED)=0;TW(page,T_RESTORED)=1;TW(page,T_RETURN_SEQ)=TW(page,T_COMMIT);
    TW(descriptor(),0x34)=ptr(input);TW(page,12)++;
    len=add(0,aud,sizeof(aud));len=add(len,vcl,sizeof(vcl));len=add(len,rpu,sizeof(rpu));
    TW(stackwords,0x1c)=len;TW(omxwords,16)=len;TW(descriptor(),0x38)=len;
    check(invoke(page,descriptor(),stackwords,fake_poll)==2&&requests==2&&TW(page,T_REQ_EL)==0,"changed EL presence refreshes metadata");
    /* An unsuccessful, missing, or mismatched prior return must leave
     * the output bytes unchanged, and stop instead of reusing them. */
    for(u32 bad=0;bad<6;bad++){
        setup();check(invoke(page,descriptor(),stackwords,fake_poll)==2,"first write");
        TW(descriptor(),0x34)=ptr(input);TW(descriptor(),0x38)=len;TW(page,12)++;
        TW(page,T_RETURN)=0;TW(page,T_RET_LEN)=native_len;TW(page,T_RET_USED)=0;TW(page,T_RESTORED)=1;TW(page,T_RETURN_SEQ)=TW(page,T_COMMIT);
        if(bad==0)TW(page,T_RETURN_SEQ)=0;
        if(bad==1)TW(page,T_RETURN)=0xffffffffu;
        if(bad==2)TW(page,T_RET_LEN)++;
        if(bad==3)TW(page,T_RET_USED)=1;
        if(bad==4)TW(page,T_RESTORED)=0;
        if(bad==5)TW(page,T_FD)=6;
        check(invoke(page,descriptor(),stackwords,fake_poll)==0&&TW(page,100)==23&&TW(page,88)==1&&TW(page,T_REUSE)==0,"unconfirmed ioctl stops");
        check(!memcmp((u8*)(uptr)TW(page,T_BUF_PTR),expected,native_len)&&!memcmp(input,original,len),"failed return leaves bytes unchanged");
    }
    setup();check(invoke(page,descriptor(),NULL,fake_poll)==0&&TW(page,88)==0,"no DQ handler");
    setup();reply_kind=1;
    for(u32 i=0;i<12;i++){TW(page,12)++;unchanged("timeout no write");}
    check(TW(page,100)==17&&TW(page,204)==12&&TW(page,T_MODE)==0,"bounded timeout");
    setup();TW(page,T_SINGLE_PIN)=1;unchanged("pinned restart refusal");
    puts("Native dynamic continuous: 4 MiB boundary, growth, OOM, 10000 writes, 9999 reuses, exact cache/refresh, MEL/Annex B, pass-through, bad returns and retry marker passed.");
    return 0;
}
