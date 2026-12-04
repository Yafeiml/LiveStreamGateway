# LiveStreamGateway 🚀

> 基于 **.NET 10** 与 **FFmpeg** 构建的高性能多平台直播流中继网关与 IPTV (M3U) 转换服务。  
> 专为 **Jellyfin / Emby / Kodi / VLC / IPTV 客户端** 打造，彻底解决各大直播平台防盗链签名过期、断流、卡顿及直播边缘漂移等痛点问题。

<p align="center">
  <img src="docs/images/dashboard.png" alt="LiveStreamGateway Web Dashboard" width="850">
</p>

---

## 🆕 v2.1.0 更新

- 💤 **按频道独立休眠与快速唤醒。** 每个频道可单独勾选「按需休眠」，无人观看超时后自动停止推流和上游探测；打开播放时即时唤醒并快速衔接正片，休眠平台未检测的 Cookie 显示为「待检测」，不再误报过期。
- ⚡ **YouTube 源复用与性能自动回退。** 自动复用未过期的 YouTube 媒体源，减少重复解析；设备性能跟不上 4K60 等高规格画质时自动降档维持流畅，并在卡片标注实际/回退画质；2160p 统一展示为 4K。
- ✨ **管理面板视觉与文案全面精简。** 统一单色线框图标与 4 行等高频道卡片，修复开关垂直对齐问题，卡片画质补齐 `OD（原画）` 等中文说明，编辑窗双开关合并单行并新增「最高画质」/「按需休眠」暗色 `?` 气泡说明。
- 🐳 **Windows / Docker 双端同步发布。** Windows x64 压缩包与 `linux/amd64`、`linux/arm64` Docker 镜像均内置 FFmpeg、yt-dlp 和 Deno。Docker 可固定使用 `ghcr.io/yafeiml/livestreamgateway:2.1.0`，或使用 `latest` 跟随更新。

完整更新内容见 [RELEASE_NOTES.md](RELEASE_NOTES.md)。升级不会自动轮换现有播放令牌。

---

## 📖 诞生背景与初衷

### 💡 为什么开发这个项目？
许多家庭的（我的）老旧显示设备（例如 **极米 H1 投影仪**、老款智能电视、旧 Android 电视盒子等），其硬件解码芯片和运存配置较低。而如今各大直播平台（虎牙、斗鱼、B站）的官方 TV 版客户端越发臃肿：
- ❌ **客户端臃肿**：充斥着复杂的 UI、礼物动画、弹幕渲染、后台广告与高占用逻辑。
- ❌ **老设备频繁卡死**：在老旧设备上直接运行官方客户端，极易引发**内存溢出、严重卡顿、发热掉帧，甚至直接闪退与系统卡死**。
- ❌ **直播源地址会过期**。部分平台使用带时效的签名，直接将临时地址填进播放器，重连时可能收到 HTTP 403。

### 🎯 架构解耦思想
本项目采用 **“边缘中转 + 轻量渲染”** 的解耦架构：
1. **中转服务（Windows / 软路由 / NAS）**：在局域网主机上运行 `LiveStreamGateway`，负责处理最繁琐的 **直播流解析、动态反防盗链重签名、FFmpeg 守护切片与 M3U 网关分发**。
2. **终端播放（极米 H1 / 电视盒子）**：老旧设备上仅需安装极其轻量、纯粹的播放客户端（如 **Jellyfin TV / Emby / Kodi / TiviMate / APTV**），老设备只需负责硬件解码播放纯净流。

> **🎉 实测效果**：极米 H1 等老旧设备彻底摆脱客户端崩溃与卡顿，秒开直播，畅享丝滑稳定的 1080P/4K 原画赛事与主播流！

---

## 🌟 核心技术亮点与解决的痛点

### 1. 🛡️ 虎牙单路 HTTP-FLV 与 HLS 回退

- 网关默认按 `AL > HS > HW > TX` 选择可用线路。本机回环端点 `/huya-flv/{channelId}` 生成当前签名并将 FFmpeg 重定向到上游 HTTP-FLV 地址。长连接断开时由网关重建 FFmpeg，避免重复接入上游缓存的历史画面。
- 当选中线路仅提供 HLS 时，网关通过 `/huya-source/{channelId}/stream.m3u8` 解析主清单，在会话中优先沿用同一边缘子清单，并结合节目时间和分片序号判断是否接入新窗口。

### 2. ⚡ 直播边缘漂移与长时间播放变卡 (Live Edge Drift)
- **痛点**：HLS 直播采用滑动窗口切片（Sliding Window）。当客户端网络轻微波动或解码延迟，播放位置逐渐落后于最新分片，最终请求到已被服务端删除的旧分片导致 404、严重卡顿、慢动作。
- **解决方案**：
  - 稳健切片策略：`-hls_time 3 -hls_list_size 15 -hls_delete_threshold 10`；媒体序号以 Unix 时间起步，重启后分片文件名不复用，并用 `DISCONTINUITY` 与节目时间戳安全衔接新时间轴。
  - 注入 `#EXT-X-ALLOW-CACHE:NO` 标签，强制 Jellyfin 等客户端紧跟实时直播边缘。
  - 动态剥离 `#EXT-X-ENDLIST` 标记，避免推流短暂重连时播放器误判直播结束自动退出。
  - 后台结合 FFmpeg timestamp discontinuity、跳段和 `Non-monotonic DTS` 持续证据识别异常时间线；单次校正先观察，旧证据过期后重新判定，自动恢复共用 90 秒冷却与单频道限流。
  - 恢复前有界保留故障前/故障时清单、FFmpeg 日志、最近 stderr、输出清单和引用分片，用于追查偶发的卡顿或音频变调。

### 3. 🎯 优先转封装，按需兼容转码
- 兼容的直播音视频可以直接复制到 HLS 分片。等待画面与直播编码不兼容，或 YouTube 返回 VP9 / AV1 视频等情况，需要额外的编码算力。

### 4. 🔗 智能链接净化与自动秒级识别
- 任意粘贴包含复杂长追踪参数（如 `?hotRank=...&session_id=...`）的直播链接，系统自动过滤并净化为标准 URL；
- 面板识别虎牙、斗鱼和 B 站的直播间，也能区分 YouTube 单场视频与频道直播入口。

### 5. ⚡ 平台 Cookie 权威真伪鉴权 & 定时健康巡检
- 虎牙、斗鱼和 B 站按平台接口检查登录状态。YouTube 显示 Cookie 配置状态，直播解析返回该会话可选的画质。
- 后台守护进程每隔 **30 分钟** 自动进行静默健康巡检；
- 大盘卡片极简状态联动，过期失效时自动以 **🔴 已过期** 红色醒目预警。

### 6. 📺 完美的 IPTV / Jellyfin 协议适配与守护自愈
- 提供便于电视端手动输入的 6 位数字播放令牌 M3U 端点 (`http://<ip>:9898/p/<token>.m3u`)，同一来源 10 分钟内连续输错 5 次会锁定 10 分钟；
- 可在管理面板关闭播放令牌鉴权，供完全不对公网开放的可信局域网环境使用；
- 支持独立频道使能开关，未启用频道自动停止推流并从 M3U 列表中过滤；
- 内置后台健康巡检，同时监控 HLS 清单新鲜度和媒体连续性；遇到卡流、断流或未标记的时间线跳变时，仅自动重建受影响频道。

---

## 🛠️ 支持平台

<table width="100%">
  <thead>
    <tr>
      <th width="120" align="left" nowrap>平台</th>
      <th width="140" align="center" nowrap>状态</th>
      <th width="195" align="center" nowrap>最高画质支持</th>
      <th width="368" align="left" nowrap>说明</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td align="left" nowrap><strong>虎牙直播</strong></td>
      <td align="center" nowrap>🟢 完美支持</td>
      <td align="center" nowrap>4K / 原画 / 蓝光</td>
      <td align="left" nowrap>支持动态反防盗链、自动重签、Cookie 鉴权</td>
    </tr>
    <tr>
      <td align="left" nowrap><strong>斗鱼直播</strong></td>
      <td align="center" nowrap>🟢 完美支持</td>
      <td align="center" nowrap>原画 / 蓝光 8M</td>
      <td align="left" nowrap>支持房间长短号解析、Cookie 鉴权</td>
    </tr>
    <tr>
      <td align="left" nowrap><strong>哔哩哔哩</strong></td>
      <td align="center" nowrap>🟢 完美支持</td>
      <td align="center" nowrap>4K / 原画 1080P60</td>
      <td align="left" nowrap>支持大会员高码率/高帧率流、Cookie 鉴权</td>
    </tr>
    <tr>
      <td align="left" nowrap><strong>YouTube Live</strong></td>
      <td align="center" nowrap>单场直播 / 频道追播</td>
      <td align="center" nowrap>默认优先 4K60</td>
      <td align="left">默认匿名，可选 Cookie、标题筛选和画质上限</td>
    </tr>
  </tbody>
</table>

---

## 🏗️ 架构流程图

```text
[虎牙 / 斗鱼 / B站 / YouTube Live]
             │
             ▼ (平台 API 解析 & 动态签名计算)
[LiveStreamGateway 中继网关 (Windows / NAS)]
             │
             ├─► [上游接入] ──► 虎牙 HTTP-FLV / HLS 回退、YouTube 清单或自适应分片
             │          │
             │          ▼
             ├─► [FFmpeg 守护引擎] ──► 合并音视频、转封装或按需转码，输出 HLS
             │          │
             │          ▼
             └─► [Kestrel HTTP 服务 (默认端口 9898)]
                        │
                        ├─► /p/{token}.m3u (默认：6 位数字令牌鉴权)
                        ├─► /p/{token}/live/{channelId}/stream.m3u8
                        └─► /jellyfin.m3u、/live/* (关闭令牌鉴权时)
                                │
                                ▼
       [极米 H1 / Android 电视盒子 / Apple TV / PC]
       (运行 Jellyfin / Emby / Kodi / TiviMate / APTV)
```

---

## 🖥️ 现代化 Web 管理后台

程序启动后，直接在浏览器中打开：
👉 **`http://<主机IP>:9898`** (本地访问 `http://localhost:9898`)

即可进入现代简洁、自适应移动端的可视化管理控制台：

- 📊 **实时状态大盘**：实时展示当前活跃推流数、服务运行时间、各频道推流状态与重试计数；
- 📺 **频道热重载管理**：在网页端直接**添加、编辑、删除**频道，或者**一键开关、一键重启推流**；支持拖动直播卡片调整频道顺序并自动持久化，改动**实时热生效，无需重启服务**；
- 🔗 **一键识别录入**：粘贴任意直播间复杂链接，一键净化并自动识别平台、标题与房间号；
- 🍪 **平台 Cookie 管理**　虎牙、斗鱼和 B 站可检测登录状态。YouTube 可粘贴或导入 Cookie，卡片分别显示配置状态及实播画质。
- ▶️ **内置 HLS 试播播放器**：采用 hls.js 并监控 PTS/音频解码与真实播放进度；检测到未标记时间线跳变、音频参数变化或持续停滞时，会释放旧 MediaSource 并有界重建播放器；
- 📋 **一键复制 M3U 订阅源**：一键复制 Jellyfin / IPTV 调谐器链接。
- 🔐 **管理员登录保护**：未设置密码时自动进入 Web 首次使用引导；频道、Cookie、主机地址、指标等所有管理 API 均需要登录，密码仅保存 PBKDF2 加盐哈希，支持退出登录和在线修改密码；
- 🔑 **独立播放访问令牌**：新生成令牌为便于电视端输入的 6 位纯数字，并带错误重试锁定；不依赖网页登录状态，管理端可复制、轮换或关闭令牌鉴权，已登录管理员轮换时无需重复输入密码；
- 🕶️ **Cookie 原文不回传**：浏览器只接收平台 Cookie 的配置状态，旧 Cookie 不会通过 API 回显。

> [!IMPORTANT]
> Jellyfin/IPTV 的播放端点不要求网页登录，因此管理会话过期不会导致断流。默认启用 6 位数字令牌鉴权；关闭后将使用 `/jellyfin.m3u` 与 `/live/*` 无令牌地址，任何能访问服务端口的设备均可播放，只应在完全不对公网开放的可信局域网中使用。纯 HTTP 无法防止令牌被同网段窃听，跨越不可信网络时请配置 HTTPS 反向代理。

---

## ▶️ YouTube 单场直播与频道追播

在「添加直播频道」中选择要保存的入口。两种方式都可加入现有的 Jellyfin / IPTV 播放列表。

| 观看方式 | 在网关中填写 | 开播与结束 |
|---|---|---|
| 指定一场比赛 | YouTube 的 `watch?v=…`、`youtu.be/…`、`/live/视频ID` 或 `/embed/视频ID` 地址 | 始终跟随这个视频 ID。该场结束后显示「直播已结束」，每 6 小时复查一次。 |
| 跟随多日赛事 | 例如 `https://www.youtube.com/@pgl/live`。也支持 `/channel/UC…`、`/c/…`、`/user/…` 入口及其 `/live`、`/streams` 形式。 | 当前没有匹配的直播时等待开播；下一场符合条件的直播会接入同一个频道。 |

**同时追 A/B 舞台**　用同一频道入口添加两个网关频道，在「标题筛选」分别填写 `[A]` 和 `[B]`。筛选按标题包含的文字匹配，忽略大小写。留空时优先使用频道当前的直播；填写时在最近 15 项直播列表中查找对应舞台。同一入口、同一 Cookie 身份的列表共享 90 秒。

**画质上限**　在网关的「添加 / 编辑直播频道 → 画质等级」中选择。自动档优先选择最高 `2160p60`。未开播或已预约时也可预选 `2160p60`、`1440p60`、`1080p60`、`1080p`、`720p60`、`720p` 或 `480p`。开播后先选同时满足分辨率和帧率上限的最高档。如果只有帧率超限，网关保留分辨率上限，优先选该分辨率的最低可用帧率；如果所有分辨率都超限，则选最低可用分辨率及其最低帧率。例如预设 `1080p`、上游仅有 `1080p60` 和 `720p60`，实际会选 `1080p60`。频道卡片显示网关已输出分片的实测画质。Jellyfin 再次转码后的设备端画质可在 Jellyfin 播放信息中查看。

**登录态与重试**　公开直播默认匿名解析。可在「管理平台 Cookie → YouTube → 编辑」粘贴 YouTube 网页请求的单行 Cookie，或导入仅含 YouTube 域名的 Netscape 格式 `cookies.txt`。未开播或已预约每 2～3 分钟探测一次；遇到人机验证或 Cookie 失效，重试间隔依次为 5、15、30 分钟，普通解析错误则为 60、120、300 秒。换 Cookie、保存频道或手动重启频道会重置对应退避。可用画质取决于上游给当前会话提供的音视频格式。

**转封装与转码**　网关会检查常规 HLS / DASH 和实时自适应分片，配对同一直播的音视频轨。若自适应分片启动检查失败，会尝试可用的常规源。H.264 / H.265 视频可直接复制；需要转为 H.264 时，360p～2160p 可探测适合本机的硬件编码器，按分辨率和帧率设置码率，硬件不可用时使用软件编码。

Windows 发布包和 Docker 镜像均内置 yt-dlp 和 Deno。从源码运行时，可将两者放在网关程序目录、加入系统 `PATH`，或用 `LIVESTREAMGATEWAY_YTDLP_PATH` 和 `LIVESTREAMGATEWAY_DENO_PATH` 指定可执行文件的绝对路径。

## 📺 等待开播与直播中断提示

可以提前在 Jellyfin 选择已启用的频道，也可以点击面板中「未开播」频道的试播按钮。平台确认主播未开播后，原播放地址会显示「频道暂未开播，开播后将自动播放」。画面采用中灰背景，只有文字上方的小灯缓慢明暗变化。面板继续显示主播的实际状态。

观看期间，网关按频道检查开播状态，多位观众共享同一次检查。检测到开播并取得两个连续、可解码的真实分片后，网关自动接入直播。观众可以留在同一频道。离开后，按需模式会在空闲超时后释放播放资源。

首次等待默认使用 H.264。网关在本次运行中识别过该频道的直播编码后，会优先沿用它。如果开播后的编码与等待画面一致，且分片时长适合当前播放清单，直播视频直接转封装。若 H.264 与 H.265 编码不同，或直播分片超过当前清单声明的时长，网关会通过本地 FFmpeg 转换视频并复制音频。转换期间会额外占用 CPU，同一频道的观众共享这一次转换。

已经选台并开始观看后，如果上游推流进程退出，或连续一段时间没有新分片，网关会在原频道播放每秒 60 帧的静音提示动画「直播信号暂时中断，正在重试…」。H.264 和 HEVC（H.265）频道使用各自编码的 1080p 中灰背景提示片，色彩使用有限范围 BT.709。后台继续重试上游，收到两个连续且通过关键帧检查的真实分片后自动切回直播。Jellyfin 与面板试播沿用原播放地址，正常观看时直接转封装直播。

播放器会先播完已经缓冲的内容，因此看到提示和恢复画面的时间会因设备而异。观看中途若平台明确报告主播下播，频道会回到等待开播画面。临时网络故障使用「正在重试」提示。纯音频或其他未匹配到中断提示片的编码在故障期间继续等待真实分片。

## 🛣️ 虎牙线路质量检测与自动恢复

虎牙频道默认通过单条 HTTP-FLV 线路拉流。上游连接中断后，网关重新启动 FFmpeg，继续向原有 Jellyfin 和电视播放地址输出。当前线路可用时继续使用该线路，确认线路异常后才切换到通过探测的备线。

当选中线路只提供 HLS 时，网关使用 HLS 拉流。在同一会话最近 30 秒内出现至少两个独立分片的真实取片失败，或输出清单停滞时，后台会按需独立抽样探测线路。

- **自动切线**。如果本机 FFmpeg 支持分片重试，虎牙分片首次打开失败时会再尝试一次，重试后仍被跳过才计入丢片。旧版 FFmpeg 继续按打开失败记录。当 30 秒内有两个不同编号的分片丢失，或两次报告分片过期且相隔至少 5 秒，网关会结合实际出片情况判断。输出连续 10 秒没有新分片、备线取片也通过验证时，即使当前线路的子清单无法独立探测，仍可切到备线。输出已经恢复时继续使用当前线路。
- **备用线路验证**。只有备用线路清单推进、两个完整 TS 分片通过封装检查、下载用时不超过其媒体时长的 65%，网关才会切换。依据持续丢片切线时，网关会在探测结束和实际切换前核对最后一个输出分片的序号，期间已产出新片就取消该次切换。
- **清单超时后退出**。如果 FFmpeg 在清单重载超时、分片过期后异常退出，网关会在恢复规则允许时重新验证备线。同一退出会话最多发起一轮备线探测，面板或播放器同时重试也只触发一次恢复。备线验证通过后才切换，否则按原线路的恢复规则重建。
- **控制恢复频率**：线路最短驻留 90 秒，探测冷却 30 秒，失败线路隔离 3 分钟；切线、时间线恢复、FFmpeg 退出和输出停滞共用每频道 90 秒冷却、10 分钟最多 3 次的自动恢复预算。全部候选失败时保留当前线路并退避，不会来回盲切。
- **播放地址不变**：不调整画质，不轮换令牌，不要求播放器重新登录，也不改 M3U/HLS 订阅地址。切线会重建一次推流进程和时间线，播放器可能短暂缓冲，并非无缝切换。
- **可追查记录**：每频道 HLS 目录的 `lifecycle.log` / `lifecycle.previous.log` 记录 UTC 时间、线路 CDN/主机、探测结果和恢复原因；日志有界轮转，不记录签名地址、Cookie 或播放令牌。探测是传输与 TS 封装层检查，不等于长期播放或音视频解码保证。
- **定位清单卡顿**。在频道日志中查找 `event=playlist-refresh`。记录包含本机刷新锁的等待时间、主清单和子清单各自的 HTTP 状态及响应头和正文耗时。失败时还会记录具体阶段，以及是否使用短期缓存。正常刷新按分钟采样，耗时达到 2 秒的刷新单独记录。因清单超时退出而切线的记录包含 `evidence=playlist-timeout-exit`。

备用线路独立探测。FLV 探测校验文件头并读取实际流数据，HLS 探测可读取可信虎牙入口返回的公网 IP 子清单，验证分片时使用该子清单的源站。

---

<a id="admin-password-setup"></a>
## 🔐 首次访问引导：在面板中创建管理员密码

> [!IMPORTANT]
> **LiveStreamGateway 没有默认管理员密码。** 首次部署，或从没有管理员密码的旧版本升级后，直接访问 Web 面板即可进入创建密码引导，不再需要手工调用 `/api/auth/setup`。

### Docker / NAS 首次设置

1. 启动容器后，在浏览器访问 `http://<NAS或主机IP>:9898`；
2. 面板会自动显示 **“首次使用 · 创建管理员密码”**，而不是普通登录框；
3. 输入并确认一个 **12～256 个字符**的管理员密码；
4. 点击 **“创建密码并进入控制台”**。设置成功后会自动登录，并同时生成独立的 Jellyfin / IPTV 播放令牌。

首次设置不需要默认密码、初始化码或容器命令。无论使用 `localhost`、局域网 IP、Docker/NAS 地址还是 HTTPS 反向代理访问，操作方式都相同。

> [!WARNING]
> 如果服务直接暴露在公网，请在首次启动后立即访问面板完成密码设置，并优先通过防火墙、访问控制或 HTTPS 反向代理限制管理端入口。密码创建完成后，所有管理 API 仍会受到登录会话保护。

### Windows 原生 EXE / 源码运行首次设置

启动 `LiveStreamGateway.exe` 后，程序会在 Windows 系统托盘中运行，不再显示滚动日志黑窗。通过托盘菜单打开 Web 控制台，或访问 `http://localhost:9898`（其它设备使用 `http://<运行主机IP>:9898`）。面板会自动显示创建密码引导，输入并确认新密码即可进入控制台，不需要额外初始化码。源码运行 `dotnet run` 时的首次设置方式相同。

### 从旧版本升级

- Windows 用户先退出旧进程，再解压新版并启动；保留原有 `config.json`。从 v1.7.0 起，Windows 发布包仅提供 `config.example.json`，不会预置 `config.json`；首次部署会自动创建实际配置，覆盖升级不会因包内默认配置误清空原配置。
- `AdminPasswordHash` 不存在或为空时，升级后第一次访问自动进入创建密码引导；原有频道、Cookie、推流模式等配置不会被清空；
- 已经设置过管理员密码的实例仍显示普通登录界面，不会重新触发初始化流程；
- 首次设置会自动生成新的 6 位数字播放令牌。已经配置的旧长令牌升级后继续有效，只有主动轮换时才会替换为 6 位数字；
- 如果提交时提示配置写入失败，请检查宿主机映射的 `config.json` 是否为普通文件，以及容器是否拥有写权限。

### 常见问题

| 现象 | 原因与处理方法 |
| :--- | :--- |
| 页面仍显示普通登录界面 | `config.json` 中已经存在管理员密码哈希。请使用原密码登录，或按下方忘记密码流程安全重置。 |
| 提示“密码配置写入失败” | 检查持久化的 `config.json` 是否存在、是否为普通文件，以及容器或程序是否拥有写权限。 |

### 轮换播放令牌

登录管理面板后，点击顶部 **“播放令牌”**，再点击 **“更换令牌”** 并确认，即可生成新令牌，**无需再次输入管理员密码**。操作仍要求有效的管理员登录会话；完成后其它旧管理会话会失效，当前会话保持登录。

升级本身不会自动轮换令牌。启用播放令牌鉴权时，主动轮换会使旧 M3U、HLS 和分片地址立即失效，请将新 M3U 地址同步到 Jellyfin / IPTV 客户端；关闭鉴权时，无令牌地址保持不变。管理员退出登录或会话过期不会中断独立播放地址。

### 修改密码与忘记密码

- **已知当前密码**：登录管理端，点击顶部 **“修改密码”**，输入当前密码和新密码即可。其它管理会话会失效，但播放令牌不变，Jellyfin / IPTV 中的现有 M3U 地址无需更新。
- **忘记密码**：由于 `config.json` 中只保存不可逆哈希，项目无法显示、导出或找回原密码。需要执行安全重置：

  1. Docker 用户停止 `live-stream-gateway` 容器；原生运行用户完全退出程序；
  2. 备份 `config.json`（Docker 用户备份宿主机映射的文件，原生运行用户备份程序目录中的文件），不要删除频道、Cookie 等其它配置；
  3. 仅把 `AdminPasswordHash`、`PlaybackTokenHash`、`PlaybackTokenEncrypted` 三个字段的值改为空字符串 `""`；
  4. 重新启动容器或程序，再次访问 Web 面板并按照首次访问引导创建新密码。

> [!WARNING]
> 忘记密码后的安全重置会生成新的 6 位数字播放令牌。启用令牌鉴权时，旧 M3U、HLS 和分片地址会立即失效，必须把管理端显示的新 M3U 地址同步到 Jellyfin / IPTV 客户端；关闭鉴权时，无令牌地址保持不变。重置前务必备份 `config.json`，不要通过删除整个配置文件来重置密码。

不要把 SSH 密码、系统 `root` 密码或直播平台 Cookie 复用为管理员密码。管理员密码只以 `PBKDF2-SHA256` 哈希写入 `config.json`；播放令牌只保存 SHA-256 摘要及由管理员密码通过 AES-256-GCM 加密的恢复密文。

---

## 🐳 Docker / NAS 极速部署

官方 Docker 镜像支持 `linux/amd64` 与 `linux/arm64`。以下示例固定使用 `ghcr.io/yafeiml/livestreamgateway:2.1.0`；希望跟随最新发布时可将标签改为 `latest`。

### 方式 1：Docker Compose 一键启动（推荐）

在任意目录下创建 `docker-compose.yml`：

```yaml
services:
  live-stream-gateway:
    image: ghcr.io/yafeiml/livestreamgateway:2.1.0
    container_name: live-stream-gateway
    restart: unless-stopped
    ports:
      - "9898:9898"
    volumes:
      # 持久化配置文件（请确保本地当前目录下有 config.json，可从 config.example.json 复制）
      - ./config.json:/app/config.json
    tmpfs:
      # 【NAS 核心保护优化】将 HLS 切片缓存挂载到系统内存（512M 足够多路并发推流），避免读写机械硬盘导致磨损
      - /app/hls_stream:size=512M,mode=1777
    environment:
      - TZ=Asia/Shanghai
      - ASPNETCORE_ENVIRONMENT=Production
    # 日志轮转配置：单文件限制 50MB，最多保留 3 个文件，避免长期运行占满磁盘
    logging:
      driver: "json-file"
      options:
        max-size: "50m"
        max-file: "3"
    # 容器健康检查
    healthcheck:
      test: ["CMD", "curl", "-f", "-s", "http://localhost:9898/api/health"]
      interval: 30s
      timeout: 5s
      retries: 3
      start_period: 15s
    # 内存资源限制
    deploy:
      resources:
        limits:
          memory: 1G
```

在同级目录下执行启动：
```bash
# 1. 首次部署时取示例配置，升级时沿用已有文件
test -e config.json || curl -fsSL https://raw.githubusercontent.com/Yafeiml/LiveStreamGateway/v2.1.0/config.example.json -o config.json

# 2. 启动容器
docker compose up -d

# 3. 确认容器已启动；然后打开 Web 面板按首次访问引导创建密码
docker compose ps
```

> [!IMPORTANT]
> 容器启动后没有可供尝试的默认密码。请直接访问 `http://<NAS或主机IP>:9898`，按照[首次访问引导](#admin-password-setup)创建密码；不需要查看容器日志或执行初始化命令。

> [!NOTE]
> 活动的媒体连续性异常会使 `/api/health` 和 `/api/ready` 暂时返回 HTTP 503，Docker 因此可能短暂显示 `unhealthy`；程序会在容器内自动重建异常频道，当前 Compose 不会因该状态重启整个容器。证据快照位于 `hls_stream/<频道>/diagnostics/`；该目录在 tmpfs 中，可跨单频道 FFmpeg 重启保留，但容器重建后不保证存在。

#### 🔄 Docker 一键升级

使用固定标签时，先将 Compose 中的镜像标签改为目标版本，再在原目录拉取镜像并重建容器。保留现有 `config.json` 挂载。
- **Windows 用户**：直接双击仓库自带的 `upgrade.bat` 脚本即可全自动拉取最新镜像、平滑更新并清理旧镜像。
- **Linux / NAS 用户**：在 `docker-compose.yml` 所在目录执行：
  ```bash
  docker compose pull && docker compose up -d --remove-orphans && docker image prune -f
  ```

### 方式 2：Docker 命令行启动

```bash
docker run -d \
  --name live-stream-gateway \
  --restart unless-stopped \
  -p 9898:9898 \
  -v $(pwd)/config.json:/app/config.json \
  --tmpfs /app/hls_stream:size=512M \
  -e TZ=Asia/Shanghai \
  ghcr.io/yafeiml/livestreamgateway:2.1.0
```

容器启动后，请访问 `http://<NAS的IP>:9898`，按照[首次访问引导](#admin-password-setup)在面板中创建密码并进入管理界面。

> [!WARNING]
> ### ⚠️ Windows Docker Desktop / WSL2 部署警告
> **强烈不建议在 Windows Docker Desktop（WSL2 后端）中长期常驻运行多路直播流，尤其不要使用 `"StreamingMode": "AlwaysOn"`。**
> 
> **根因分析**：
> 直播持续拉流会产生高密度的 HLS 网络请求与连接重建。Docker Desktop 的所有容器网络流量均由 Windows 宿主机进程 `com.docker.backend.exe` 转发代理。在部分 Windows 环境下，该代理层可能无法正常释放 TCP 端口和网络缓冲区，导致宿主机 `com.docker.backend.exe` 虚拟内存持续暴涨，最终引发：
> - Windows 物理内存与虚拟分页内存耗尽（系统事件 2004 资源耗尽告警）；
> - Docker Desktop 崩溃无响应，导致所有容器被迫中断；
> - 宿主机 TCP 端口耗尽或系统卡死。
> 
> *注：该泄漏发生在 Docker Desktop 宿主机网络代理层，限制容器内存或修改 `.wslconfig` 内存上限均无法根治。*
> 
> **推荐运行方式**：
> 1. **首选**：原生 Linux Docker Engine（如群晖、威联通、Unraid、飞牛 OS、TrueNAS 或 Linux 主机/软路由）；
> 2. **次选**：Hyper-V / VMware 独立 Linux 虚拟机中的 Docker Engine；
> 3. **Windows 个人电脑**：直接下载 Releases 页面提供的 **Windows 原生独立版 EXE**（解压即跑，不经过 Docker 代理层）；
> 4. **若必须在 Windows Docker Desktop 中使用**：请务必保持使用默认的 **`"StreamingMode": "OnDemand"`（按需推流）**，避免无人观看时持续产生媒体流量。

---

## 🚀 本地 Windows / 源码使用说明

### 步骤 1：准备运行环境
1. 确保安装了 [.NET 10 Runtime / SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（如果从 [Releases](https://github.com/Yafeiml/LiveStreamGateway/releases) 下载独立版则无需安装 .NET，解压即跑）。
2. **准备 FFmpeg**（支持以下任选一种方式）：
   - **方式 1（最简单）**：从 Releases 下载 Windows x64 完整压缩包，其中包含 `ffmpeg.exe`、`yt-dlp.exe` 和 `deno.exe`。
   - **方式 2（环境变量）**：程序会**自动扫描系统 `PATH` 环境变量**，已有 FFmpeg 的电脑无需额外配置。
   - **方式 3（Windows 终端一行命令安装）**：在终端运行 `winget install Gyan.FFmpeg` 即可全自动安装。

### 步骤 2：启动服务

Windows 独立版解压后直接双击 `LiveStreamGateway.exe`，程序常驻系统托盘，不显示控制台黑窗。托盘仅提供以下操作：

- **打开 Web 控制台**：使用默认浏览器打开本机管理页面（默认 `http://127.0.0.1:9898/`）；
- **开机自启**：勾选后，在当前用户下次登录 Windows 时自动启动网关；取消勾选即可关闭，不需要管理员权限；
- **退出**：停止网关及其 FFmpeg 推流进程，并退出托盘。

自启启动的是完整网关服务，沿用已有推流配置：`AlwaysOn` 模式自动拉起启用频道，`OnDemand` 模式仍保持按需推流（包括已配置的预热频道）。这里的“开机自启”指用户登录后启动，不是登录前运行的 Windows 服务。Releases 独立版自带所需的 .NET 运行时和 FFmpeg，无需额外安装托盘组件。

源码默认保持跨平台控制台模式，在项目目录下执行：

```bash
dotnet run
```

在 Windows 上调试托盘模式，或自行发布 Windows 独立版时，显式启用 `EnableWindowsTray`：

```powershell
# 源码运行 Windows 托盘模式
dotnet run -p:EnableWindowsTray=true

# 自行发布 Windows x64 独立版时另配 FFmpeg；接入 YouTube 还需 yt-dlp 和 Deno
dotnet publish LiveStreamGateway.csproj -c Release -r win-x64 --self-contained true -p:EnableWindowsTray=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o ./publish-win-x64
```

托盘模式使用 C#/.NET 自带的 WinForms `NotifyIcon`。只有显式启用时才使用 Windows 目标框架；默认 `net10.0` 构建、测试及 Linux/Docker 部署不变。

#### 源码依赖与回归测试

源码构建与测试需要 .NET 10 SDK；仅运行自包含 Releases 版本不需要安装 SDK。测试依赖版本统一维护在 `tests/Directory.Packages.props`，使用 xUnit v3 和 Microsoft.Testing.Platform，`global.json` 仅指定测试运行平台，不锁定 SDK 补丁版本。

测试平台传递依赖的 ApplicationInsights 暂时保留 2.x：其当前使用的 `TrackEvent` 重载已在 3.x 中移除，需等待上游完成适配，不能单独强制升级。

```powershell
# 跨平台回归测试
dotnet test --solution LiveStreamGateway.sln -c Release

# Windows 专用回归测试（仅在 Windows 上运行）
dotnet test --project tests/LiveStreamGateway.Windows.Tests/LiveStreamGateway.Windows.Tests.csproj -c Release

# YouTube 画质选择前端测试
node --test tests/web/youtube-qualities.test.cjs

# 使用 Coverlet 收集跨平台测试覆盖率
dotnet test --project tests/LiveStreamGateway.Tests/LiveStreamGateway.Tests.csproj -c Release --coverlet
```

前端 hls.js 固定为已验证的稳定版本；GitHub Actions 和 .NET 10 Docker 基础镜像沿用稳定主版本通道。Windows 发布包在构建时下载 FFmpeg 最新稳定版，Docker 内的 FFmpeg 则使用基础发行版维护的 apt 软件包。

### 步骤 3：设置管理员密码并登录

程序没有默认管理员密码。首次运行后访问 `http://localhost:9898`，面板会自动显示[首次设置引导](#admin-password-setup)；输入并确认新密码后会自动登录，不需要初始化码。随后可在管理端复制带 6 位数字令牌的 M3U 地址，或按需关闭令牌鉴权。

### 步骤 4：在客户端中挂载播放

#### 方式 A：接入 Jellyfin / Emby（推荐，极米 H1 / 电视盒端）
1. 登录 Jellyfin / Emby 管理后台。
2. 进入 **控制台 -> 电视 (Live TV)** -> **电视源 (Tuner Devices)**。
3. 点击 **添加**，类型选择 **M3U 播放列表 (M3U Tuner)**。
4. **文件或 URL** 填写：
   ```text
   http://<运行主机的局域网IP>:9898/p/<6位播放令牌>.m3u
   ```
   如果已在管理面板关闭令牌鉴权，则填写：
   ```text
   http://<运行主机的局域网IP>:9898/jellyfin.m3u
   ```
5. 保存后，在电视端（如极米 H1 上的 Jellyfin 客户端）打开 **“直播电视” (Live TV)**，即可看到所有频道并流畅播放！

> 升级兼容：已经配置在客户端中的 `/p/<令牌>/jellyfin.m3u` 旧地址仍可继续使用；面板从本版本开始默认显示更易手动输入的 `/p/<6位令牌>.m3u`。

#### 方式 B：接入通用 IPTV 播放器 (TiviMate / APTV / PotPlayer / VLC)
- 直接在播放器中添加订阅源 URL：
  ```text
  http://<运行主机的局域网IP>:9898/p/<6位播放令牌>.m3u
  ```
- 关闭令牌鉴权时，订阅源改为 `http://<运行主机的局域网IP>:9898/jellyfin.m3u`；
- 或单独播放单个频道：
  ```text
  http://<运行主机的局域网IP>:9898/p/<播放令牌>/live/<频道Id>/stream.m3u8
  ```

---

## ⚙️ 配置文件详细说明 (`config.json`)

配置文件包含 **管理密码哈希**、**播放令牌摘要/密文及鉴权开关**、**全局推流与网络参数**、**CookieProfiles（凭据池）** 与 **Channels（频道列表）**。`AdminPasswordHash`、`PlaybackTokenHash`、`PlaybackTokenEncrypted` 均由初始化或轮换接口自动写入，请勿手工填写明文；`PlaybackTokenAuthEnabled` 默认为 `true`。

### 完整配置示例

```json
{
  "CustomHost": "",
  "AdminPasswordHash": "",
  "PlaybackTokenHash": "",
  "PlaybackTokenEncrypted": "",
  "PlaybackTokenAuthEnabled": true,
  "StreamingMode": "AlwaysOn",
  "IdleTimeoutSeconds": 300,
  "StartupTimeoutSeconds": 30,
  "PrewarmEnabledChannels": [],
  "CookieProfiles": {
    "huya": "guid=xxx; udb_guiddata=xxx; udb_biztoken=xxx; ...",
    "douyu": "（可选：填入斗鱼网页版 Cookie）",
    "bilibili": "（可选：填入 B 站网页版 Cookie）"
  },
  "Channels": [
    {
      "Id": "huya_eslcs",
      "Name": "虎牙-CS赛事",
      "Platform": "huya",
      "Url": "https://www.huya.com/eslcs",
      "Quality": "OD",
      "CookieProfileKey": "huya",
      "Enable": true
    },
    {
      "Id": "douyu_dota2",
      "Name": "斗鱼-DOTA2赛事",
      "Platform": "douyu",
      "Url": "https://www.douyu.com/9999",
      "Quality": "OD",
      "CookieProfileKey": "douyu",
      "Enable": true
    },
    {
      "Id": "huya_streamer_backup",
      "Name": "虎牙-备用频道",
      "Platform": "huya",
      "Url": "https://www.huya.com/660004",
      "Quality": "OD",
      "CookieProfileKey": "huya",
      "Enable": false
    }
  ]
}
```

### 字段说明表

#### 1. 全局核心配置项
| 字段 | 类型 | 默认值 | 说明 |
| :--- | :--- | :---: | :--- |
| `StreamingMode` | string | `"AlwaysOn"` | **推流模式**：<br>• `"AlwaysOn"`（默认）：全天候常驻推流模式，所有启用频道保持后台持续切片转流，客户端进入零等待秒开；<br>• `"OnDemand"`：按需推流，无客户端观看时 FFmpeg 自动待机（零媒体流量），用户打开播放时自动秒级拉起（推荐用于 Windows Docker Desktop 或带宽紧张场景）。 |
| `IdleTimeoutSeconds` | int | `300` | **空闲待机超时（秒）**：在 `OnDemand` 模式下，当最后一个播放客户端停止请求超过该秒数后，网关自动停止该频道的 FFmpeg 进程以节省带宽与系统资源。 |
| `StartupTimeoutSeconds` | int | `30` | **启动等待超时（秒）**：在 `OnDemand` 模式下，客户端首次访问触发 FFmpeg 启动时，等待生成首个 HLS 切片播放列表的最大容忍时长。 |
| `PrewarmEnabledChannels` | string[] | `[]` | **预热启动频道 ID 列表**：在 `OnDemand` 模式下，允许指定某些核心赛事或高频频道在程序启动时立即拉起 FFmpeg，无需等待首次播放请求。 |
| `CustomHost` | string | `""` | **局域网真实主机 IP / 域名**：在 Docker 容器化桥接网络或通过 `localhost` 访问时，可显式指定 NAS/电脑真实 IP（如 `192.168.10.2`），生成的 M3U 与流地址将自动固定使用该地址。留空则自适应客户端 Host。可在 Web 控制台随时点击修改。 |

#### 2. `CookieProfiles`（凭据池）
| 字段 | 类型 | 说明 |
| :--- | :--- | :--- |
| `Key` (如 `huya`) | string | 平台代号（`huya` / `douyu` / `bilibili` / `youtube`） |
| `Value` | string | 管理面板支持粘贴各平台的 Cookie。YouTube 会将粘贴的内容转换为 yt-dlp 使用的格式，也支持导入已有的 `cookies.txt`。可选画质由平台提供。 |

#### 3. `Channels`（频道列表）
| 字段 | 类型 | 必填 | 说明 |
| :--- | :--- | :---: | :--- |
| `Id` | string | 是 | 频道唯一英文字符串标识（用于 HLS 路由与缓存目录命名，如 `huya_eslcs`） |
| `Name` | string | 是 | 频道显示名称（在 Jellyfin / IPTV 电视列表中展示的频道名） |
| `Platform` | string | 是 | 可选 `huya`（虎牙）、`douyu`（斗鱼）、`bilibili`（B 站）、`youtube`（YouTube 单场或频道直播） |
| `Url` | string | 是 | 直播间的完整网页 URL（支持房间号、靓号或个性域名） |
| `TitleFilter` | string | 否 | YouTube 频道入口的标题筛选，忽略大小写；例如 `[A]`。留空时跟随当前直播。 |
| `Quality` | string | 否 | 虎牙、斗鱼、B 站可用 `OD`（原画）/ `BD`（蓝光）/ `HD`（超清）/ `SD`（高清）。YouTube 支持自动或指定清晰度与帧率，如 `2160p60`。 |
| `CookieProfileKey` | string | 否 | 关联的 CookieProfile 键名（如 `huya`），留空或不填则使用免登录画质 |
| `Enable` | bool | 否 | **频道开关**：`true` 正常拉流并导出到 M3U；`false` 禁用该频道（自动释放进程且不显示在列表中） |

---

## 📄 开源许可证

本项目基于 [MIT 许可证](LICENSE) 开源。仅供个人技术研究、局域网家庭多媒体串流与老旧设备复用交流，严禁用于任何商业营利用途。
