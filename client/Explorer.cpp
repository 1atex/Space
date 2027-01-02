// User-scoped Explorer command. Runs in the shell: no CLR, network, disk scans or credentials.
#define UNICODE
#define _UNICODE
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shobjidl.h>
#include <shlobj.h>
#include <shlwapi.h>
#include <strsafe.h>
#include <new>
static HMODULE instance;
static LONG objects;
// Matches ExplorerBridge.MenuId. The command DLL can change without restarting Explorer.
#define MENU_VERSION HIBYTE(SPACE_MAJOR),LOBYTE(SPACE_MAJOR),HIBYTE(SPACE_MINOR),LOBYTE(SPACE_MINOR),HIBYTE(SPACE_BUILD),LOBYTE(SPACE_BUILD)
static const CLSID cls={0x4fde6d7e,0x9587,0x4acc,{0xba,0x72,MENU_VERSION}};
static const CLSID pinCls={0xd8f80ff4,0x1927,0x4750,{0x93,0xea,MENU_VERSION}};
static const CLSID driveCls={0x2698b95c,0x9861,0x46aa,{0x90,0x75,MENU_VERSION}};
static const CLSID sendCls={0xa6bfa1b0,0xe9d2,0x44c7,{0xb0,0x63,MENU_VERSION}};
static const CLSID overlayBase={0xa6bfa1b0,0xe9d2,0x44c7,{0xb0,0x63,0x32,0x0b,0x94,0xe9,0x41,0x34}};
enum Action : DWORD {Root=0, Invite, Link, Access, Request, Pin, Auto, Cloud, Free, History, Create, Favorite, Watch, Versions, Send, Web, Share, Properties, Badge, NotifyReady, NotifyFile, OpenApp, Delivery};
static constexpr Action folders[]={Delivery,Favorite,Watch,NotifyReady,Invite,Link,Access,Request,OpenApp,Web,Pin,Auto,Cloud,Free,History,Properties};
static constexpr Action files[]={Link,NotifyFile,Share,OpenApp,Web,Versions,Watch,History,Properties};
BOOL WINAPI DllMain(HMODULE h,DWORD reason,LPVOID) {
    if(reason==DLL_PROCESS_ATTACH)instance=h;
    return TRUE;
}
static DWORD setting(PCWSTR name){
    DWORD value=0,size=sizeof value;
    if(RegGetValueW(HKEY_CURRENT_USER,L"Software\\SpaceDrive\\Explorer",name,RRF_RT_REG_DWORD,NULL,&value,&size))return 0;
    return value;
}
static DWORD ask(PCWSTR path,size_t len,bool pin,Action op,bool invoke){
    HWND window=(HWND)LongToHandle((LONG)setting(L"Window"));
    DWORD pid=0;
    if(!window||!GetWindowThreadProcessId(window,&pid)||!pid||pid!=setting(L"Process"))return 0;
    DWORD_PTR result=0;
    DWORD action=0x53503900u|DWORD(op)|(pin?0x40u:0)|(invoke?0x80u:0);
    COPYDATASTRUCT data={action,(DWORD)(len*2),const_cast<PWSTR>(path)};
    if(!SendMessageTimeoutW(window,WM_COPYDATA,0,(LPARAM)&data,
           SMTO_ABORTIFHUNG|SMTO_BLOCK|SMTO_ERRORONEXIT,invoke?1000:op==Badge?20:120,&result))return 0;
    return result<=8?(DWORD)result:0;
}
static HRESULT iconPath(PWSTR file,int size,DWORD state){
    if(!file||size<=0)return E_INVALIDARG;
    DWORD n=GetModuleFileNameW(instance,file,size);
    if(!n||n>=(DWORD)size)return E_FAIL;
    auto p=wcsrchr(file,L'\\');
    if(!p)return E_FAIL;
    return StringCchPrintfW(p+1,size-(p+1-file),L"status%u.ico",state?state:1);
}
static DWORD query(IShellItemArray* items,bool pin,Action op,bool invoke=false){
    DWORD n=0;
    if(!items||FAILED(items->GetCount(&n))||n!=1)return 0;
    IShellItem* item=nullptr;
    if(FAILED(items->GetItemAt(0,&item)))return 0;
    PWSTR path=nullptr;
    HRESULT hr=item->GetDisplayName(SIGDN_FILESYSPATH,&path);
    item->Release();
    if(FAILED(hr)||!path)return 0;
    DWORD result=0;
    size_t len=wcslen(path);
    if(len>=3&&len<=8192&&path[1]==L':'&&path[2]==L'\\'){
        DWORD drive=setting(L"Letter"), letter=path[0]&~32;
        if(drive&&letter>=L'A'&&letter<=L'Z'&&
           (op==Send ? len>=4&&letter!=drive :
             letter==drive&&(op==Create?len==3:len>=4&&(pin||wcschr(path+3,L'\\')))))
            result=ask(path,len,pin,op,invoke);
    }
    CoTaskMemFree(path);
    return result;
}
struct Command final : IExplorerCommand {
    LONG refs=1;
    const bool pin;
    const Action op;
    explicit Command(bool folder,Action verb=Root):pin(folder),op(verb){InterlockedIncrement(&objects);}
    ~Command(){InterlockedDecrement(&objects);}
    STDMETHODIMP QueryInterface(REFIID id,void** p) override{
        if(!p)return E_POINTER;
        *p=nullptr;
        if(id!=IID_IUnknown && id!=__uuidof(IExplorerCommand))return E_NOINTERFACE;
        *p=static_cast<IExplorerCommand*>(this);AddRef();return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override{return InterlockedIncrement(&refs);}
    ULONG STDMETHODCALLTYPE Release() override{LONG r=InterlockedDecrement(&refs);if(!r)delete this;return r;}
    STDMETHODIMP GetTitle(IShellItemArray* items, PWSTR* text) override{
        if(!text)return E_POINTER;
        const bool en=setting(L"English")==1;
        if(op==Root){
            static const PCWSTR ru[]={L"Veldisk",L"Veldisk · Облако",L"Veldisk · Отправка",L"Veldisk · Пауза",L"Veldisk · Ошибка",L"Veldisk · В очереди",L"Veldisk · На этом ПК",L"Veldisk · Редактируется",L"Veldisk · Часть в кеше"};
            static const PCWSTR eng[]={L"Veldisk",L"Veldisk · Online only",L"Veldisk · Uploading",L"Veldisk · Paused",L"Veldisk · Error",L"Veldisk · Queued",L"Veldisk · On this PC",L"Veldisk · Editing",L"Veldisk · Partially cached"};
            return SHStrDupW((en?eng:ru)[query(items,pin,op)],text);
        }
        if(op==Link&&pin)return SHStrDupW(en?L"Share…":L"Поделиться…",text);
        if(op==Favorite&&query(items,pin,op)==2)return SHStrDupW(en?L"Remove from favorites":L"Убрать из избранного",text);
        if(op==Watch&&!pin)return SHStrDupW(en?L"Notify about this file":L"Уведомлять о файле",text);
        static const PCWSTR ru[]={L"Veldisk",L"Пригласить людей",L"Скопировать ссылку",
            L"Управление доступом",L"Запросить файлы",L"Всегда на этом ПК",L"Автоматически",
            L"Только в облаке",L"Освободить место",L"История изменений",L"Создать общую папку",
            L"В избранное",L"Уведомлять о файлах",L"Предыдущие версии",L"Отправить через Veldisk Drop",L"Открыть в браузере",L"Поделиться…",L"Свойства Veldisk",L"Veldisk",L"Сообщить о готовности",L"Уведомить о файле…",L"Открыть в Veldisk",L"Отправить сборку…"};
        static const PCWSTR eng[]={L"Veldisk",L"Invite people",L"Copy link",L"Manage access",L"Request files",
            L"Always on this PC",L"Automatic",L"Online only",L"Free up space",L"History",L"Create shared folder",
            L"Add to favorites",L"Notify about files",L"Previous versions",L"Send via Veldisk Drop",L"Open in browser",L"Share…",L"Veldisk properties",L"Veldisk",L"Notify when ready",L"Notify someone…",L"Open in Veldisk",L"Send a snapshot…"};
        static_assert(ARRAYSIZE(eng)==Delivery+1 && ARRAYSIZE(ru)==ARRAYSIZE(eng));
        return SHStrDupW((en?eng:ru)[op],text);
    }
    STDMETHODIMP GetIcon(IShellItemArray* items,PWSTR* out) override{
        if(!out)return E_POINTER;
        *out=nullptr;
        if(op!=Root&&op!=Create&&op!=Send)return E_NOTIMPL;
        wchar_t file[1024]={};
        DWORD state=op==Root?query(items,pin,op):op==Send?2:1;
        if(FAILED(iconPath(file,ARRAYSIZE(file),state)))return E_FAIL;
        return SHStrDupW(file,out);
    }
    STDMETHODIMP GetToolTip(IShellItemArray*,PWSTR* text) override{
        if(!text)return E_POINTER;
        const bool en=setting(L"English")==1;
        if(op==Pin)return SHStrDupW(en?L"Keep a read-only copy of this folder offline":L"Сохранить папку для чтения без интернета",text);
        if(op==Favorite)return SHStrDupW(en?L"Open quickly from the Veldisk tray icon":L"Быстрый доступ через значок Veldisk у часов",text);
        if(op==Watch)return SHStrDupW(en?L"Get alerts for new or changed files":L"Уведомления о появлении или изменении файла",text);
        if(op==Versions)return SHStrDupW(en?L"Restore a previous version as a separate copy":L"Восстановить предыдущую версию отдельной копией",text);
        if(op==Link&&!pin)return SHStrDupW(en?L"A 7-day link for people with folder access":L"Ссылка на 7 дней для участников с доступом к папке",text);
        if(op==NotifyFile)return SHStrDupW(en?L"Choose who to notify about this upload":L"Выберите, кому сообщить о загруженном файле",text);
        if(op==Delivery)return SHStrDupW(en?L"Deliver a fixed copy of this folder and track receipts":L"Отправить зафиксированную версию папки и отслеживать получение",text);
        if(op==NotifyReady)return SHStrDupW(en?L"Notify people when files finish uploading":L"Уведомить участников, когда все файлы загрузятся",text);
        *text=nullptr;return E_NOTIMPL;
    }
    STDMETHODIMP GetCanonicalName(GUID* id) override{
        if(!id)return E_POINTER;
        if(op==Create){*id=driveCls;return S_OK;}
        if(op==Send){*id=sendCls;return S_OK;}
        *id=pin?pinCls:cls;id->Data1+=DWORD(op);return S_OK;
    }
    STDMETHODIMP GetState(IShellItemArray* items,BOOL,EXPCMDSTATE* state) override{
        if(!state)return E_POINTER;
        *state=query(items,pin,op)?ECS_ENABLED:ECS_HIDDEN;return S_OK;
    }
    STDMETHODIMP Invoke(IShellItemArray* items,IBindCtx*) override{
        if(op==Root)return S_FALSE;
        return query(items,pin,op,true)?S_OK:S_FALSE;
    }
    STDMETHODIMP GetFlags(EXPCMDFLAGS* flags) override{
        if(!flags)return E_POINTER;
        *flags=op==Root?ECF_HASSUBCOMMANDS:ECF_DEFAULT;return S_OK;
    }
    STDMETHODIMP EnumSubCommands(IEnumExplorerCommand** sub) override;
};

struct Children final : IEnumExplorerCommand {
    LONG refs=1;
    const bool pin;
    ULONG pos;
    explicit Children(bool folder,ULONG at=0):pin(folder),pos(at){InterlockedIncrement(&objects);}
    ~Children(){InterlockedDecrement(&objects);}
    ULONG count() const{return pin?ARRAYSIZE(folders):ARRAYSIZE(files);}
    STDMETHODIMP QueryInterface(REFIID id,void** p) override{
        if(!p)return E_POINTER;
        *p=nullptr;
        if(id!=IID_IUnknown && id!=__uuidof(IEnumExplorerCommand))return E_NOINTERFACE;
        *p=static_cast<IEnumExplorerCommand*>(this);AddRef();return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override{return InterlockedIncrement(&refs);}
    ULONG STDMETHODCALLTYPE Release() override{LONG r=InterlockedDecrement(&refs);if(!r)delete this;return r;}
    STDMETHODIMP Next(ULONG n,IExplorerCommand** result,ULONG* got) override{
        if(!result||(!got&&n!=1))return E_POINTER;
        if(got)*got=0;
        ULONG i=0;
        for(;i<n&&pos+i<count();i++){
            result[i]=new(std::nothrow) Command(pin,pin?folders[pos+i]:files[pos+i]);
            if(!result[i]){
                while(i){--i;result[i]->Release();result[i]=nullptr;}
                return E_OUTOFMEMORY;
            }
        }
        pos+=i;
        if(got)*got=i;
        return i==n?S_OK:S_FALSE;
    }
    STDMETHODIMP Skip(ULONG n) override{
        if(n>count()-pos){pos=count();return S_FALSE;}
        pos+=n;return S_OK;
    }
    STDMETHODIMP Reset() override{pos=0;return S_OK;}
    STDMETHODIMP Clone(IEnumExplorerCommand** other) override{
        if(!other)return E_POINTER;
        *other=new(std::nothrow) Children(pin,pos);return *other?S_OK:E_OUTOFMEMORY;
    }
};
STDMETHODIMP Command::EnumSubCommands(IEnumExplorerCommand** sub){
    if(!sub)return E_POINTER;
    *sub=nullptr;
    if(op!=Root)return E_NOTIMPL;
    *sub=new(std::nothrow) Children(pin);return *sub?S_OK:E_OUTOFMEMORY;
}
// Explorer probes each registered overlay for every item. Fail fast off-drive
// and reuse the answer for consecutive probes of the same item on this thread.
static DWORD badgeFor(PCWSTR path,bool folder){
    if(!path||!path[0]||path[1]!=L':'||path[2]!=L'\\'||!path[3])return 0;
    struct Probe {
        ULONGLONG letterUntil,until;
        DWORD letter,value;
        bool folder;
        WCHAR path[MAX_PATH];
    };
    static thread_local Probe cache={};
    ULONGLONG now=GetTickCount64();
    if(now>=cache.letterUntil){
        cache.letter=setting(L"Letter");
        cache.letterUntil=now+750;
    }
    if(!cache.letter||(path[0]&~32)!=cache.letter)return 0;
    if(now<cache.until&&folder==cache.folder&&!wcscmp(cache.path,path))return cache.value;
    size_t len=wcsnlen(path,8193);
    if(len>8192)return 0;
    DWORD state=ask(path,len,folder,Badge,false);
    if(len<ARRAYSIZE(cache.path)){
        cache.until=now+150;
        cache.folder=folder;
        cache.value=state==5?3:state==8?0:state;
        StringCchCopyW(cache.path,ARRAYSIZE(cache.path),path);
        return cache.value;
    }
    return state==5?3:state==8?0:state;
}
struct Overlay final : IShellIconOverlayIdentifier {
    LONG refs=1;
    const DWORD state;
    explicit Overlay(DWORD value):state(value){InterlockedIncrement(&objects);}
    ~Overlay(){InterlockedDecrement(&objects);}
    STDMETHODIMP QueryInterface(REFIID id,void** p) override{
        if(!p)return E_POINTER;
        *p=nullptr;
        if(id!=IID_IUnknown && id!=__uuidof(IShellIconOverlayIdentifier))return E_NOINTERFACE;
        *p=static_cast<IShellIconOverlayIdentifier*>(this);AddRef();return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override{return InterlockedIncrement(&refs);}
    ULONG STDMETHODCALLTYPE Release() override{LONG r=InterlockedDecrement(&refs);if(!r)delete this;return r;}
    STDMETHODIMP IsMemberOf(PCWSTR path,DWORD attributes) override{
        return badgeFor(path,(attributes&FILE_ATTRIBUTE_DIRECTORY)!=0)==state?S_OK:S_FALSE;
    }
    STDMETHODIMP GetOverlayInfo(PWSTR file,int size,int* index,DWORD* flags) override{
        if(!index||!flags)return E_POINTER;
        *index=0;*flags=ISIOI_ICONFILE|ISIOI_ICONINDEX;
        return iconPath(file,size,state);
    }
    STDMETHODIMP GetPriority(int* priority) override{
        if(!priority)return E_POINTER;
        *priority=50;return S_OK;
    }
};
struct Factory final : IClassFactory {
    const bool folder;
    const Action verb;
    const DWORD state;
    explicit Factory(bool pin,Action command=Root,DWORD icon=0):folder(pin),verb(command),state(icon){}
    STDMETHODIMP QueryInterface(REFIID id,void** p) override{
        if(!p)return E_POINTER;
        *p=nullptr;
        if(id!=IID_IUnknown && id!=IID_IClassFactory)return E_NOINTERFACE;
        *p=static_cast<IClassFactory*>(this);AddRef();return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override{InterlockedIncrement(&objects);return 2;}
    ULONG STDMETHODCALLTYPE Release() override{InterlockedDecrement(&objects);return 1;}
    STDMETHODIMP CreateInstance(IUnknown* outer,REFIID id,void** p) override{
        if(outer)return CLASS_E_NOAGGREGATION;
        IUnknown* c=verb==Badge?static_cast<IUnknown*>(new(std::nothrow) Overlay(state)):
                                 static_cast<IUnknown*>(new(std::nothrow) Command(folder,verb));
        if(!c)return E_OUTOFMEMORY;
        auto hr=c->QueryInterface(id,p);c->Release();return hr;
    }
    STDMETHODIMP LockServer(BOOL lock) override{if(lock)AddRef();else Release();return S_OK;}
};
#pragma comment(linker,"/EXPORT:DllGetClassObject,PRIVATE")
#pragma comment(linker,"/EXPORT:DllCanUnloadNow,PRIVATE")
STDAPI DllGetClassObject(REFCLSID id,REFIID iid,void** p){
    static Factory files(false),folders(true),drives(true,Create),send(false,Send);
    static Factory badges[]={Factory(false,Badge,1),Factory(false,Badge,2),Factory(false,Badge,3),
                             Factory(false,Badge,4),Factory(false,Badge,6),Factory(false,Badge,7)};
    if(!p)return E_POINTER;
    *p=nullptr;
    if(id==sendCls)return send.QueryInterface(iid,p);
    CLSID base=id;
    base.Data1=overlayBase.Data1;
    DWORD delta=id.Data1-overlayBase.Data1;
    if(base==overlayBase&&delta>=1&&delta<=ARRAYSIZE(badges))return badges[delta-1].QueryInterface(iid,p);
    if(id==driveCls)return drives.QueryInterface(iid,p);
    if(id==pinCls)return folders.QueryInterface(iid,p);
    return id==cls?files.QueryInterface(iid,p):CLASS_E_CLASSNOTAVAILABLE;
}
STDAPI DllCanUnloadNow(){
    return InterlockedCompareExchange(&objects,0,0)==0?S_OK:S_FALSE;
}
