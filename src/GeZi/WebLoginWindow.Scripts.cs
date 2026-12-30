// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// WebLoginWindow partial（拆分自 WebLoginWindow.cs）：内嵌登录脚本注入、令牌/ Cookie 读取与轮询

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using GeZi.Core.Api;
using GeZi.Core.Accounts;
using GeZi.Core.Support;
using GeZi.Providers;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Xunlei;
using GeZi.Providers.C139;
using GeZi.Providers.Pan115;
using GeZi.Providers.Tianyi;
using GeZi.Providers.PikPak;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;
using GeZi.Services;

namespace GeZi
{
    internal sealed partial class WebLoginWindow : Window
{
        private void StartPolling()
        {
            _poll = new System.Windows.Threading.DispatcherTimer { Interval = PollInterval };
            _poll.Tick += async (s, e) => await PollOnceAsync();
            _poll.Start();
        }

        /// <summary>阿里 / 迅雷是不是"令牌型"网盘 —— 它们的登录态**不在 Cookie 里**， 而是网页登录后写进 localStorage 的一个令牌（阿里是 OAuth 的 refresh_token，迅雷是 pan_to…</summary>
        private bool IsTokenKind
        {
            // 令牌型统一判据（阿里/迅雷/PikPak）；PikPak 实际走账密小窗，不会开本窗。
            get { return CredentialPolicies.IsTokenKind(_kind); }
        }

        private async Task PollOnceAsync()
        {
            if (_finished || _validating || _web.CoreWebView2 == null)
                return;

            if (IsTokenKind)
            {
                await PollTokenOnceAsync();
                return;
            }

            string cookie;
            try
            {
                cookie = await ReadCookieStringAsync();
            }
            catch
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(cookie))
                return;

            // ① 廉价预检：关键字段不齐就是登录中间态，别浪费一次网络请求。
            // 但要**把当前拿到了什么显示出来** —— 否则用户只能看到"一直在等"，
            if (!LooksPlausible(cookie))
            {
                // 🚨 2026-11-03：界面只留一句人话，技术细节进日志。
                // AGENTS.md 二十·文案规范明确禁止它们出现在界面上。
                SetStatus("等待登录…");
                _log?.Invoke("[登录] 已读到 " + CountCookies(cookie) + " 个 Cookie，尚未出现 "
                    + RequiredFieldsHint() + "（技术细节，仅日志）");
                return;
            }

            // ② 同一份凭证刚校验失败过，等它变化（或超时）再试
            if (cookie == _lastFailedCookie)
                return;

            // ③ 节流：校验走真实网络
            if (DateTime.UtcNow - _lastValidateAt < ValidateThrottle)
                return;

            _lastValidateAt = DateTime.UtcNow;
            _validating = true;
            try
            {
                SetStatus("正在验证…", "TextPrimaryBrush");

                var v = await ValidateAsync(cookie);
                if (v.Ok)
                {
                    _finished = true;
                    try { _poll?.Stop(); } catch { /* 登录已判定成功；轮询计时器停不下来也会在窗口关闭时再停一次 */ }

                    SetStatus("登录成功：" + v.Nick, "SuccessBrush");
                    _log?.Invoke("[登录] " + PanUrlParser.DisplayNameOf(_kind) + " 登录成功: " + v.Nick);

                    var cap = new LoginCapture
                    {
                        Credential = cookie,
                        Nick = v.Nick ?? "",
                        AvatarUrl = v.AvatarUrl ?? "",
                        AccountId = v.AccountId ?? "",
                        AccountSig = v.AccountSig ?? "",
                        Prevalidated = true,
                        QuarkClient = v.QuarkClient,
                        Provider = v.Provider,
                    };
                    v.QuarkClient = null;
                    v.Provider = null;
                    try { _onCaptured?.Invoke(cap); }
                    finally { if (!cap.Adopted) cap.Dispose(); }
                    Close();
                    return;
                }

                v.DisposeUnused();
                // 校验失败视为中间态，记下来继续等
                _lastFailedCookie = cookie;
                SetStatus("等待登录…");
            }
            finally
            {
                _validating = false;
            }
        }

        /// <summary>阿里 / 迅雷的轮询：从 localStorage 取令牌 → 真实校验 → 回调。</summary>
        private async Task PollTokenOnceAsync()
        {
            string token;
            try
            {
                token = await ReadTokenAsync();
            }
            catch
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                // 状态栏只留一句人话；存储结构诊断只进日志，不往界面堆括号。
                const string text = "等待登录…";
                if (text != _lastStatusText)
                {
                    _lastStatusText = text;
                    _status.Text = text;
                }
                await DumpStorageKeysOnceAsync();
                return;
            }

            if (token == _lastFailedCookie)
                return;

            if (DateTime.UtcNow - _lastValidateAt < ValidateThrottle)
                return;

            _lastValidateAt = DateTime.UtcNow;
            _validating = true;
            try
            {
                SetStatus("正在验证…", "TextPrimaryBrush");

                var v = await ValidateTokenAsync(token);
                if (v.Ok)
                {
                    _finished = true;
                    try { _poll?.Stop(); } catch { /* 令牌登录已成功并即将关窗；OnClosed 还会再停一次轮询，这里失败不影响结果 */ }

                    SetStatus("登录成功：" + v.Nick, "SuccessBrush");
                    _log?.Invoke("[登录] " + PanUrlParser.DisplayNameOf(_kind) + " 登录成功: " + v.Nick);

                    // 2026-12-26：校验过程轮换了令牌（PikPak/阿里）→ 交回新令牌，旧令牌已作废。
                    var cap = new LoginCapture
                    {
                        Credential = string.IsNullOrEmpty(v.NewToken) ? token : v.NewToken,
                        Nick = v.Nick ?? "",
                        AvatarUrl = v.AvatarUrl ?? "",
                        AccountId = v.AccountId ?? "",
                        AccountSig = v.AccountSig ?? "",
                        Prevalidated = true,
                        Provider = v.Provider,
                    };
                    v.Provider = null;
                    try { _onCaptured?.Invoke(cap); }
                    finally { if (!cap.Adopted) cap.Dispose(); }
                    Close();
                    return;
                }

                v.DisposeUnused();
                _lastFailedCookie = token;
                SetStatus("等待登录…");
            }
            finally
            {
                _validating = false;
            }
        }

        /// <summary>从网页的 localStorage 里读登录令牌。</summary>
        private async Task<string> ReadTokenAsync()
        {
            if (_web?.CoreWebView2 == null)
                return "";

            string script = _kind == PanKind.Aliyun ? AliyunTokenScript
                : _kind == PanKind.PikPak ? PikPakTokenScript
                : XunleiTokenScript;

            string raw = await _web.CoreWebView2.ExecuteScriptAsync(script);
            return UnquoteJsString(raw);
        }

        /// <summary>读一次 sessionStorage / localStorage 的「键名 = 值结构」，拼成一行短文本。</summary>
        private async Task<string> DescribeStorageAsync()
        {
            if (_web?.CoreWebView2 == null)
                return "";
            try
            {
                // 输出「键名=值结构」而不是键名列表：只看键名无法区分
                string js = "(function(){try{"
                          + "function shape(v){"
                          + "  if(!v) return 'empty';"
                          + "  try{"
                          + "    var o=JSON.parse(v);"
                          + "    if(Array.isArray(o)) return 'array['+o.length+']';"
                          + "    if(o&&typeof o==='object') return 'obj{'+Object.keys(o).join('|')+'}';"
                          + "    return typeof o;"
                          + "  }catch(e){ return 'raw'+v.length; }"
                          + "}"
                          + "function dump(store,label){"
                          + "  var out=[];"
                          + "  try{"
                          + "    for(var i=0;i<store.length;i++){"
                          + "      var k=store.key(i)||'';"
                          + "      out.push(k+'='+shape(store.getItem(k)||''));"
                          + "    }"
                          + "  }catch(e){ out.push('<'+e.message+'>'); }"
                          + "  return out.length? label+'{'+out.join('; ')+'}' : label+'{}';"
                          + "}"
                          + "return dump(sessionStorage,'S')+' '+dump(localStorage,'L');"
                          + "}catch(e){return '';}})()";
                string raw = await _web.CoreWebView2.ExecuteScriptAsync(js);
                string keys = UnquoteJsString(raw);
                if (string.IsNullOrWhiteSpace(keys))
                    return "";
                keys = keys.Replace("\n", " ").Replace("\r", " ");
                // 状态栏高度有限，超长就截断：键名通常够定位，值结构后半段可省。
                return keys.Length > 200 ? keys.Substring(0, 200) + "…" : keys;
            }
            catch
            {
                // 诊断失败不影响主流程
                return "";
            }
        }

        /// <summary>读不到令牌时把存储结构记一次日志（只记一次：轮询每两秒一次，否则刷屏）。</summary>
        private async Task DumpStorageKeysOnceAsync()
        {
            if (_diagLogged)
                return;
            _diagLogged = true;
            try
            {
                // 🚨 2026-11-07：原来把整串 storage Cookie 结构拼进日志（142 次、每行数百字符），
                _log?.Invoke("[登录] " + PanUrlParser.DisplayNameOf(_kind)
                    + " 未找到令牌，请点「登录账号」重新登录。");
            }
            catch
            {
                // 诊断失败不影响主流程
            }
        }

        /// <summary>阿里云盘：令牌是 token 这个键里的一个 JSON 对象， 含 access_token，**可能**含 refresh_token。</summary>
        private const string AliyunTokenScript =
            @"(function(){
                try{
                  function store(name){
                    try{ return window[name]; }catch(e){ return null; }
                  }
                  function get(name, key){
                    var s=store(name);
                    if(!s) return null;
                    try{ return s.getItem(key); }catch(e){ return null; }
                  }
                  function keysOf(name){
                    var out=[];
                    var s=store(name);
                    if(!s) return out;
                    try{ for(var i=0;i<s.length;i++) out.push(s.key(i)); }catch(e){}
                    return out;
                  }
                  function parse(v){
                    if(!v) return null;
                    try{ return JSON.parse(v); }catch(e){ return null; }
                  }
                  // 递归找含 access_token / refresh_token 的那一层。
                  // 阿里把令牌包在对象里，有时还套一层字符串，所以要看穿几层。
                  function fields(o, depth){
                    if(!o || depth>4) return null;
                    if(typeof o==='string'){ return fields(parse(o), depth+1); }
                    if(Array.isArray(o)){
                      for(var i=0;i<o.length;i++){ var r=fields(o[i],depth+1); if(r) return r; }
                      return null;
                    }
                    if(typeof o!=='object') return null;
                    var a=o.access_token||o.accessToken||'';
                    var r=o.refresh_token||o.refreshToken||'';
                    if(typeof a==='string' && typeof r==='string' && (a||r)) return {a:a,r:r};
                    var nest=o.credentials||o.token||o.data||o.tokenInfo;
                    if(nest) return fields(nest, depth+1);
                    return null;
                  }
                  function good(t, min){
                    if(!t||typeof t!=='string') return '';
                    t=t.trim();
                    if(t.length<min) return '';
                    if(t==='null'||t==='undefined') return '';
                    return t;
                  }
                  var STORES=['sessionStorage','localStorage'];
                  var KEYS=['token','aliyundrive_token','aliyun_token','token_v2','openToken'];
                  var bestAccess='';
                  // 第一轮：已知键名，两个 storage 都看
                  for(var si=0; si<STORES.length; si++){
                    for(var ki=0; ki<KEYS.length; ki++){
                      var f=fields(parse(get(STORES[si],KEYS[ki])),0);
                      if(!f) continue;
                      var r=good(f.r,60);
                      if(r) return 'rt:'+r;                 // 有 refresh_token 立刻收工
                      var a=good(f.a,60);
                      if(a && !bestAccess) bestAccess=a;    // 先记下，继续找 refresh_token
                    }
                  }
                  // 第二轮：键名里带 token 的都扫一遍
                  for(var sj=0; sj<STORES.length; sj++){
                    var ks=keysOf(STORES[sj]);
                    for(var j=0;j<ks.length;j++){
                      var k=ks[j]||'';
                      if(k.toLowerCase().indexOf('token')<0) continue;
                      var f2=fields(parse(get(STORES[sj],k)),0);
                      if(!f2) continue;
                      var r2=good(f2.r,60);
                      if(r2) return 'rt:'+r2;
                      var a2=good(f2.a,60);
                      if(a2 && !bestAccess) bestAccess=a2;
                    }
                  }
                  return bestAccess ? ('at:'+bestAccess) : '';
                }catch(e){ return ''; }
              })()";

        /// <summary>迅雷云盘：令牌在 localStorage["credentials_Xqp0kJBXWhwaTpB6"] （多账号时带 @&lt;sub&gt; 后缀，sub 存在 current_sub 里），值是 JSON，含 …</summary>
        private const string XunleiTokenScript =
            @"(function(){
                try{
                  var CID='Xqp0kJBXWhwaTpB6';
                  function get(store,key){
                    try{ return store.getItem(key); }catch(e){ return null; }
                  }
                  // 迅雷把登录态写在 localStorage；sessionStorage 只在个别
                  // 版本里出现，所以 local 优先、session 兜底。
                  function raw(k){
                    var v=get(localStorage,k);
                    if(v) return v;
                    return get(sessionStorage,k)||null;
                  }
                  function allKeys(){
                    var out=[];
                    try{ for(var i=0;i<localStorage.length;i++) out.push(localStorage.key(i)); }catch(x){}
                    try{ for(var j=0;j<sessionStorage.length;j++) out.push(sessionStorage.key(j)); }catch(x){}
                    return out;
                  }
                  function parseObj(v){
                    if(!v||typeof v!=='string') return null;
                    try{
                      var o=JSON.parse(v);
                      return (o&&typeof o==='object')?o:null;
                    }catch(e){ return null; }
                  }
                  function hasToken(o){
                    return !!(o&&typeof o==='object'
                      &&(o.access_token||o.accessToken||o.token));
                  }
                  // 值可能被包成字符串 / 数组 / 对象若干层，逐层解到有令牌的那层。
                  function deep(o,d){
                    if(!o||d>4) return null;
                    if(typeof o==='string'){
                      var p=parseObj(o);
                      return p?deep(p,d+1):null;
                    }
                    if(Array.isArray(o)){
                      for(var i=0;i<o.length;i++){
                        var r=deep(o[i],d+1);
                        if(hasToken(r)) return r;
                      }
                      return null;
                    }
                    if(typeof o!=='object') return null;
                    if(hasToken(o)) return o;
                    var names=['credentials','token','data','auth','value'];
                    for(var k=0;k<names.length;k++){
                      if(o[names[k]]){
                        var r2=deep(o[names[k]],d+1);
                        if(hasToken(r2)) return r2;
                      }
                    }
                    return null;
                  }
                  function str(o,names){
                    for(var i=0;i<names.length;i++){
                      var v=o[names[i]];
                      if(typeof v==='string'&&v.trim()) return v.trim();
                    }
                    return '';
                  }
                  function good(t){
                    if(!t||typeof t!=='string') return '';
                    t=t.trim();
                    if(t.length<16) return '';
                    if(t==='null'||t==='undefined') return '';
                    return t;
                  }
                  var sub=raw('current_sub')||'';
                  var cands=[];
                  if(sub) cands.push('credentials_'+CID+'@'+sub);
                  cands.push('credentials_'+CID);
                  var o=null;
                  for(var i=0;i<cands.length;i++){
                    var p=deep(parseObj(raw(cands[i])),0);
                    if(hasToken(p)){ o=p; break; }
                  }
                  if(!o){
                    var ks=allKeys();
                    for(var j=0;j<ks.length;j++){
                      var k=(''+ks[j]).toLowerCase();
                      if(k.indexOf('credential')<0&&k.indexOf('xunlei')<0) continue;
                      var p2=deep(parseObj(raw(ks[j])),0);
                      if(hasToken(p2)){ o=p2; break; }
                    }
                  }
                  if(!o) return '';
                  var at=good(str(o,['access_token','accessToken','token']));
                  if(!at) return '';
                  var rt=good(str(o,['refresh_token','refreshToken']));
                  var sb=str(o,['sub'])||sub;
                  // captcha_<CID> 里存的是 pan 接口要的 X-Captcha-Token，
                  // 过期了就不能再带上，否则反而被判无效。
                  var cap='';
                  try{
                    // 2026-11-15: CID 不能写死 —— 迅雷网页不同入口签发的 aud 不同，
                    var ckeys=[];
                    ckeys.push('captcha_'+CID);
                    var allks=allKeys();
                    for(var q=0;q<allks.length;q++){
                      var qk=(''+allks[q]);
                      if(qk.lastIndexOf('captcha_',0)===0) ckeys.push(qk);
                    }
                    for(var r=0;r<ckeys.length && !cap;r++){
                      var c=parseObj(raw(ckeys[r]));
                      if(c&&c.token){
                        var exp=c.expires_at?Date.parse(c.expires_at):0;
                        if(!exp||exp>Date.now()) cap=good(''+c.token);
                      }
                    }
                  }catch(e){}
                  // deviceid 必须用网页自己那份：网页把它存在
                  var dev='';
                  try{
                    var dv=raw('deviceid');
                    if(dv) dev=good(''+dv);
                  }catch(e){}
                  if(!dev){
                    try{
                      var cs=(''+document.cookie).split(';');
                      for(var m=0;m<cs.length;m++){
                        var d=cs[m].replace(/^\s+/,'');
                        if(d.indexOf('deviceid=')===0){ dev=good(d.substring(9)); break; }
                      }
                    }catch(e){}
                  }
                  return 'xlrec:'+[at,rt,sb,dev,cap].join('|');
                }catch(e){ return ''; }
              })()";

        /// <summary>PikPak：网页版令牌在 localStorage/sessionStorage 的 credentials_&lt;网页clientId&gt;（多账号带 @&lt;sub&gt;），
        /// 值是嵌套 JSON 字符串，含 refresh_token；设备指纹在 deviceid/_deviceid，captcha 在 captcha_&lt;clientId&gt;。
        /// 2026-12-26：按参考项目 wenxi 的 PikPakWebLogin.readScript 重写（旧版只扫 localStorage 一层 JSON，抓不到 → 一直「未登录」）。
        /// 返回打包串 ppw:&lt;refresh_token&gt;|&lt;device_id&gt;|&lt;sub&gt;|&lt;captcha_token&gt;。</summary>
        private const string PikPakTokenScript =
            @"(function(){
                try{
                  var client='YUMx5nI8ZU8Ap8pm';
                  var prefix='credentials_'+client;
                  var stores=[];
                  try{ if(window.localStorage) stores.push(window.localStorage); }catch(e){}
                  try{ if(window.sessionStorage) stores.push(window.sessionStorage); }catch(e){}
                  function read(store,key){
                    try{
                      var v=store.getItem(key);
                      for(var d=0; d<3 && typeof v==='string'; d++){
                        var t=v.trim();
                        if(t.length===0) break;
                        var c=t.charAt(0);
                        if(c!==String.fromCharCode(34) && c!=='{' && c!=='[') break;
                        try{ v=JSON.parse(v); }catch(e){ break; }
                      }
                      return v;
                    }catch(e){ return null; }
                  }
                  function text(v){ return (typeof v==='string'||typeof v==='number') ? String(v).trim() : ''; }
                  function subject(d){ return text(d.sub||d.user_id||d.userId); }
                  var sub='';
                  for(var si=0; si<stores.length && !sub; si++) sub=text(read(stores[si],'current_sub'));
                  function decode(v){
                    for(var d=0; d<5; d++){
                      if(typeof v==='string'){ try{ v=JSON.parse(v); }catch(e){ return null; } }
                      else if(v && typeof v==='object' && !(v instanceof Array)){
                        if(v.access_token||v.accessToken||v.refresh_token||v.refreshToken) return v;
                        v=v.credentials||v.token||v.data;
                      } else return null;
                    }
                    return null;
                  }
                  for(var s=0; s<stores.length; s++){
                    var store=stores[s];
                    var keys=sub ? [prefix+'@'+sub, prefix, 'credentials@'+sub, 'credentials', 'token']
                                 : [prefix, 'credentials', 'token'];
                    for(var ki=0; ki<keys.length; ki++){
                      var data=decode(read(store,keys[ki]));
                      if(!data) continue;
                      var owner=subject(data);
                      if(sub && owner && owner!==sub) continue;
                      var declared=text(data.client_id||data.clientId);
                      if(declared && declared!==client) continue;
                      var rt=text(data.refresh_token||data.refreshToken);
                      if(!rt || rt.length<20) continue;
                      var dev=text(data.device_id||data.deviceId);
                      if(!dev){
                        for(var di=0; di<stores.length && !dev; di++){
                          var dv=text(read(stores[di],'deviceid'))||text(read(stores[di],'_deviceid'));
                          if(dv){ var seg=dv.split('.'); dev=seg[seg.length-1].slice(0,32); }
                        }
                      }
                      var cap='';
                      var cv=decode(read(store,'captcha_'+client));
                      if(cv && typeof cv==='object'){
                        var cs=subject(cv);
                        if(!cs || cs===owner) cap=text(cv.captcha_token||cv.token);
                      }
                      return 'ppw:'+rt+'|'+dev+'|'+owner+'|'+cap;
                    }
                  }
                  return '';
                }catch(e){ return ''; }
              })()";

        /// <summary>ExecuteScriptAsync 返回的是**JSON 编码过的**脚本结果 （字符串结果会带一层引号并转义），这里去掉那层壳。</summary>
        private static string UnquoteJsString(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return "";
            string s = raw.Trim();
            if (s.Length < 2 || s[0] != '"' || s[s.Length - 1] != '"')
                return s;

            // 去掉首尾引号后按 JSON 转义规则还原
            var sb = new StringBuilder(s.Length);
            int end = s.Length - 1;
            for (int i = 1; i < end; i++)
            {
                char c = s[i];
                if (c != '\\' || i + 1 >= end)
                {
                    sb.Append(c);
                    continue;
                }

                char n = s[++i];
                switch (n)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        // \uXXXX —— 4 位十六进制
                        if (i + 4 < end)
                        {
                            int code;
                            if (int.TryParse(s.Substring(i + 1, 4),
                                    System.Globalization.NumberStyles.HexNumber,
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    out code))
                            {
                                sb.Append((char)code);
                                i += 4;
                                break;
                            }
                        }
                        sb.Append('u');
                        break;
                    default:
                        // 未知转义：原样保留，别吞字符
                        sb.Append('\\').Append(n);
                        break;
                }
            }
            return sb.ToString();
        }

        /// <summary>校验阿里 / 迅雷 / PikPak 的令牌（真实网络请求）。newToken 非空时表示校验过程轮换了令牌，调用方须保存新令牌。</summary>
        private async Task<LoginValidation> ValidateTokenAsync(string token)
        {
            try
            {
                if (_kind == PanKind.Aliyun)
                {
                    // 脚本会带回 rt: / at: 前缀：前者是能续期的 refresh_token，
                    // 后者是网页只给了短期 access_token（阿里新版常见）。
                    bool shortLived = token.StartsWith("at:", StringComparison.Ordinal);
                    string value = shortLived || token.StartsWith("rt:", StringComparison.Ordinal)
                        ? token.Substring(3)
                        : token;   // 手动粘贴等旧路径没有前缀，按 refresh_token 处理
                    var a = shortLived
                        ? new AliyunClient(null, null, null, value, _aliyunDeviceId, _aliyunDevicePrivateKey)
                        : new AliyunClient(value, null, null, null, _aliyunDeviceId, _aliyunDevicePrivateKey);
                    try
                    {
                        var (ok, nick) = await a.ValidateAsync().ConfigureAwait(true);
                        if (!ok)
                        {
                            string err = shortLived ? "access_token 无效或已过期" : "refresh_token 无效或已过期";
                            a.Dispose();
                            return new LoginValidation { Ok = false, Error = err };
                        }
                        string rotated = null;
                        if (!shortLived && !string.IsNullOrEmpty(a.RefreshToken)
                            && !string.Equals(a.RefreshToken, value, StringComparison.Ordinal))
                            rotated = "rt:" + a.RefreshToken;
                        return new LoginValidation
                        {
                            Ok = true,
                            Nick = nick ?? "",
                            AvatarUrl = a.AvatarUrl ?? "",
                            AccountId = a.AccountId ?? "",
                            NewToken = rotated ?? "",
                            Provider = a,
                        };
                    }
                    catch
                    {
                        try { a.Dispose(); } catch { /* 校验抛异常时先释放临时 provider；释放失败不掩盖原始异常。 */ }
                        throw;
                    }
                }

                if (_kind == PanKind.PikPak)
                {
                    // 2026-12-26：网页令牌打包串 ppw:<rt>|<dev>|<sub>|<cap>，PikPakClient 构造内部解析（网页 client_id + 网页设备号）。
                    // 2026-12-26：PikPak 刷新会轮换 refresh_token（旧令牌立即作废）——校验成功后必须把轮换后的新令牌交回调用方，
                    // 否则后续二次校验/保存用旧令牌必报 invalid_grant（用户反馈「登录成功 2 秒后凭据已作废」）。
                    var p = new PikPakClient(token, null);
                    try
                    {
                        var (ok, nick) = await p.ValidateAsync().ConfigureAwait(true);
                        if (!ok)
                        {
                            p.Dispose();
                            return new LoginValidation { Ok = false, Error = "refresh_token 无效或已过期" };
                        }
                        return new LoginValidation
                        {
                            Ok = true,
                            Nick = nick ?? "",
                            AvatarUrl = p.AvatarUrl ?? "",
                            AccountId = p.AccountId ?? "",
                            NewToken = p.CurrentRefreshToken ?? "",
                            Provider = p,
                        };
                    }
                    catch
                    {
                        try { p.Dispose(); } catch { /* 校验抛异常时先释放临时 provider；释放失败不掩盖原始异常。 */ }
                        throw;
                    }
                }

                // 网页登录返回的是打包记录（xlrec:at|rt|sub|dev|cap），
                string at = token;
                string cap = null;
                string rt, sb, dev;
                if (XunleiProtocol.TryParseRecord(token, out at, out rt, out sb, out dev, out cap))
                {
                    // 但 device_id 必须现在就传给客户端 —— 迅雷把设备标识和登录态绑定，
                }
                var x = new XunleiClient(at, string.IsNullOrEmpty(cap) ? null : cap,
                    null, string.IsNullOrEmpty(dev) ? null : dev);
                try
                {
                    var (ok, nick) = await x.ValidateAsync().ConfigureAwait(true);
                    if (!ok)
                    {
                        string why = string.IsNullOrEmpty(x.LastError)
                            ? "pan_token 无效或已过期"
                            : "pan_token 无效：" + x.LastError;
                        x.Dispose();
                        return new LoginValidation { Ok = false, Error = why };
                    }
                    return new LoginValidation
                    {
                        Ok = true,
                        Nick = nick ?? "",
                        AvatarUrl = x.AvatarUrl ?? "",
                        AccountId = x.AccountId ?? "",
                        Provider = x,
                    };
                }
                catch
                {
                    try { x.Dispose(); } catch { /* 校验抛异常时先释放临时 provider；释放失败不掩盖原始异常。 */ }
                    throw;
                }
            }
            catch (Exception ex)
            {
                return new LoginValidation { Ok = false, Error = ex.Message ?? "" };
            }
        }

        /// <summary>从当前 WebView 实例读 Cookie（原生 API，不走外部浏览器、不碰加密数据库）。</summary>
        private async Task<string> ReadCookieStringAsync()
        {
            // 登录态可能分散在这几个域下，逐个读再合并（参考同类项目 wenxi 的做法）
            string[] urls = CookieUrlsFor(_kind);

            var merged = new List<KeyValuePair<string, string>>();
            var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var url in urls)
            {
                IReadOnlyList<CoreWebView2Cookie> list = null;
                try
                {
                    list = await _web.CoreWebView2.CookieManager.GetCookiesAsync(url);
                }
                catch
                {
                    continue;
                }
                if (list == null)
                    continue;

                foreach (var c in list)
                {
                    if (c == null || string.IsNullOrEmpty(c.Name))
                        continue;
                    string value = c.Value ?? "";
                    // 后读到的覆盖先读到的（同域名优先级更高，按 urls 顺序由泛到具体）
                    int pos;
                    if (index.TryGetValue(c.Name, out pos))
                        merged[pos] = new KeyValuePair<string, string>(c.Name, value);
                    else
                    {
                        index[c.Name] = merged.Count;
                        merged.Add(new KeyValuePair<string, string>(c.Name, value));
                    }
                }
            }

            // 兜底：按域名没读到、或关键登录 Cookie 不齐（115网盘的 pan115_session 可能只落在
            // rest.pan115.com / api.pan115.com 等子域，或只挂在当前页面地址上），
            // 再用当前页面地址和空地址各读一次补齐缺的键。
            if (merged.Count == 0 || !LooksPlausible(CookieStringOf(merged)))
            {
                var extraUrls = new List<string>();
                try
                {
                    string src = _web != null && _web.CoreWebView2 != null ? _web.CoreWebView2.Source : "";
                    if (!string.IsNullOrEmpty(src))
                        extraUrls.Add(src);
                }
                catch
                {
                    // 取当前页面地址失败：只影响兜底读哪几个域，下面仍会试空地址。
                }
                extraUrls.Add("");
                foreach (var extraUrl in extraUrls)
                {
                    try
                    {
                        var all = await _web.CoreWebView2.CookieManager.GetCookiesAsync(extraUrl);
                        if (all == null)
                            continue;
                        foreach (var c in all)
                        {
                            if (c == null || string.IsNullOrEmpty(c.Name))
                                continue;
                            if (index.ContainsKey(c.Name))
                                continue;
                            index[c.Name] = merged.Count;
                            merged.Add(new KeyValuePair<string, string>(c.Name, c.Value ?? ""));
                        }
                    }
                    catch
                    {
                        // 单个地址读不到（空地址可能不被接受）：继续试下一个；全失败就返回已读到的部分
                    }
                }
            }

            return CookieStringOf(merged);
        }

        /// <summary>把合并后的 Cookie 键值对拼成请求头串（空集合返回空串）。</summary>
        private static string CookieStringOf(List<KeyValuePair<string, string>> merged)
        {
            if (merged == null || merged.Count == 0)
                return "";
            var sb = new StringBuilder();
            foreach (var kv in merged)
            {
                if (sb.Length > 0)
                    sb.Append("; ");
                sb.Append(kv.Key).Append('=').Append(kv.Value);
            }
            return sb.ToString();
        }

        /// <summary>该网盘的 Cookie 所属域名（由泛到具体，后面的覆盖前面的）。</summary>
        private static string[] CookieUrlsFor(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Uc:
                    return new[]
                    {
                        "https://uc.cn",
                        "https://drive.uc.cn",
                        "https://pc-api.uc.cn",
                        "https://fast.uc.cn",
                    };
                case PanKind.Aliyun:
                    return new[]
                    {
                        "https://aliyundrive.com",
                        "https://www.aliyundrive.com",
                        "https://alipan.com",
                        "https://www.alipan.com",
                        "https://api.aliyundrive.com",
                    };
                case PanKind.Xunlei:
                    return new[]
                    {
                        "https://xunlei.com",
                        "https://pan.xunlei.com",
                        "https://api-pan.xunlei.com",
                    };
                case PanKind.C139:
                    // 139 登录态分散在移动云盘/彩云/和通行证三个域。
                    return new[]
                    {
                        "https://mail.10086.cn",
                        "https://caiyun.139.com",
                        "https://yun.139.com",
                    };
                case PanKind.Pan115:
                    // 115：登录 Cookie（UID/CID/SEID）下发在 115.com 域。
                    return new[]
                    {
                        "https://115.com",
                        "https://www.115.com",
                        "https://my.115.com",
                        "https://webapi.115.com",
                        "https://115cdn.com",
                    };
                case PanKind.Tianyi:
                    // 天翼：.189.cn 全域（COOKIE_LOGIN_USER 在 cloud.189.cn）。
                    return new[]
                    {
                        "https://189.cn",
                        "https://cloud.189.cn",
                    };
                default:
                    return new[] { "https://pan.quark.cn" };
            }
        }

        private bool LooksPlausible(string cookie)
        {
            switch (_kind)
            {
                case PanKind.Uc:
                    // 与 wenxi 一致：__pus 与 __puus 都存在即可（不做网络校验）
                    return UcDriveClient.LooksLikeCompleteUcCookie(cookie);
                case PanKind.Quark:
                    // 少了 __puus 就只是游客态，真实校验必然失败 —— 先在这里挡掉，
                    return cookie.IndexOf(UcConstants.CookiePus, StringComparison.Ordinal) >= 0
                        && cookie.IndexOf(QuarkConstants.LoginCookieKey, StringComparison.Ordinal) >= 0;
                case PanKind.C139:
                    // 139：authorization 或 auth_token 任一出现即算登录中间态完成。
                    return cookie.IndexOf("authorization", StringComparison.OrdinalIgnoreCase) >= 0
                        || cookie.IndexOf("auth_token", StringComparison.OrdinalIgnoreCase) >= 0;
                case PanKind.Pan115:
                    // 115：UID 是登录会话主键（UID=xxx_xxx）。
                    return cookie.IndexOf("UID=", StringComparison.OrdinalIgnoreCase) >= 0;
                case PanKind.Tianyi:
                    // 天翼：COOKIE_LOGIN_USER / LOGIN_USER 任一出现即已登录。
                    return cookie.IndexOf("COOKIE_LOGIN_USER", StringComparison.OrdinalIgnoreCase) >= 0
                        || cookie.IndexOf("LOGIN_USER", StringComparison.OrdinalIgnoreCase) >= 0;
                default:
                    // 其它网盘暂时只要求非空，交给真实校验判定
                    return cookie.Length > 20;
            }
        }

        /// <summary>统计 Cookie 串里有几个键值对（只用于状态提示）。</summary>
        private static int CountCookies(string cookie)
        {
            if (string.IsNullOrEmpty(cookie))
                return 0;
            int n = 0;
            foreach (var part in cookie.Split(';'))
            {
                if (part.IndexOf('=') > 0)
                    n++;
            }
            return n;
        }

        private static string LoginUrlFor(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Uc: return UcConstants.LoginUrl;
                // 阿里：必须用 alipan.com 域。2024 年起官网主体迁到这里，
                case PanKind.Aliyun: return "https://www.alipan.com/drive";
                case PanKind.Xunlei: return "https://pan.xunlei.com/";
                // 139：网页版入口（登录后 Cookie 落在 yun.139.com 域）。
                case PanKind.C139: return "https://yun.139.com/w/";
                // 115：官网首页（登录后 Cookie 落在 115.com 域）。
                case PanKind.Pan115: return "https://115.com/";
                // 天翼：网页版入口（COOKIE_LOGIN_USER 在 cloud.189.cn 域）。
                case PanKind.Tianyi: return "https://cloud.189.cn/web/";
                // PikPak：网页版入口（登录后 refresh_token 在 localStorage 的 credentials_* 里）。
                case PanKind.PikPak: return "https://mypikpak.com/";
                default: return "https://pan.quark.cn/";
            }
        }
    }
}
