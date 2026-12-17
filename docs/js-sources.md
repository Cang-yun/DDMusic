# JS 音源协议 v1

脚本以 UTF-8 保存为 .js，通过「设置 → 管理 JS 音源」从文件或公网 HTTPS 直链导入。脚本用 module.exports 导出对象。id 应长期保持稳定，由小写 ASCII 字母、数字、点、下划线和短横线组成。再次导入相同 id 的脚本会更新插件，原有本地曲目继续使用相同标识。

## 插件对象

| 字段或方法 | 约定 |
| --- | --- |
| id、name、version、apiVersion | 插件标识、显示名称、版本以及协议版本。apiVersion 设为 1 |
| qualities | 音源的默认档位选项，每项为字符串或含 id 与 name 的对象 |
| search(query, page) | 使音源出现在搜索菜单。返回含 tracks 和 hasMore 的分页对象，页码从 1 起 |
| getCharts() | 可选，返回排行榜数组，每项含字符串 id、name；与 getChart 一起启用发现页 |
| getChart(id, page) | 可选，按平台排名返回含 title、tracks、hasMore 的榜单页面，页码从 1 起 |
| getPlaylist(id, page) | 可选，返回含 title、tracks、hasMore 的歌单页面 |
| importPlaylist(url) | 可选，接收歌单链接，返回歌单页面或歌曲数组 |
| getMediaSource(track, quality) | 返回 HTTPS 字符串，或含 url、headers、quality、expiresAt 的对象。搭配洛雪取链的曲库可省略 |
| getLyric(track) | 可选，返回 LRC 字符串或含 lyric、translation 的对象 |
| searchLyrics(query) | 可选，返回候选数组。每项提供 title、artist、duration、lyric，可附 translation、version |

搜索、排行榜和歌单滚动到底部时会自动请求下一批，返回对象可额外提供正整数 `totalPages`。省略 `hasMore` 时，播放器会用已加载页数和总页数判断能否继续加载。

曲目字段为 id、title、artist、album、duration、artwork、data。id 使用字符串，duration 单位为秒。data 用于保存小型来源元数据。用可选的 `data.qualities` 填写该曲目可切换的档位，格式与插件的 `qualities` 一致。用可选的 `data.artworkHd` 提供播放页的高清封面 HTTPS 地址。插件也可以通过 `data.lyricUrl` 提供当前曲目的 LRC 地址，或用 `data.lyric` 和 `data.translation` 提供歌词全文及译文。把短时效音频地址放在 getMediaSource 的返回值中。音质参数为 null 时由插件选择最高可用档。实际音质已知时可用返回值的 quality 字段报告。

采用异步 Promise 方法。host.request(url, options) 提供公网 HTTPS 请求，返回 status 和 body。支持 GET、HEAD、POST，options 可含 method、headers、body、form、timeout。代理转发支持 Referer、User-Agent、Origin、Accept。可用 [示例音源](../examples/sample-source.js) 检查接口。

脚本在播放器之外的工作进程运行。连续调用可以复用进程和无 Cookie 的 HTTP 连接，每次调用都会创建独立的 JavaScript 环境，脚本不能依赖上一次调用的全局变量。前台最多并行执行 3 个请求。进入低功耗模式后释放空闲进程，新的请求串行执行，空闲约 1 秒后退出。前台最后一个进程空闲约 12 秒后退出。超时或取消执行中的请求会丢弃对应进程。

## 洛雪取链脚本

普通 JS 音源和洛雪脚本共用一个启用名额。启用洛雪脚本后，播放器从该脚本的 `inited` 事件读取平台及 `qualitys`，将内置曲库的曲目元数据转换成洛雪的 `musicInfo`，再按歌曲和脚本同时支持的档位调用 `musicUrl`。切换脚本会保留每个脚本的平台选择。停用的脚本不参与播放、搜索或换源。普通 JS 音源需要自行提供播放地址。旧索引中的音质声明会从原脚本恢复。

`musicUrl` 可以返回公网 HTTP 或 HTTPS 字符串。播放器取链失败时会在同一脚本已启用的其他曲库查找同版本歌曲。`lx.request` 提供回调式请求和响应头、原始响应字节、状态及响应内容。兼容层还提供常用缓冲区编码、随机字节及 MD5。依赖其他 Node 模块或额外宿主 API 的脚本可能需要调整。[洛雪协议](https://lxmusic.toside.cn/desktop/custom-source) · [取链事件实现](https://github.com/lyswhut/lx-music-desktop/blob/84b463818107c13933505d937519f3554225f537/src/main/modules/userApi/renderer/preload.js) · [歌曲元数据转换](https://github.com/lyswhut/lx-music-desktop/blob/84b463818107c13933505d937519f3554225f537/src/common/utils/tools.ts)

## 音质声明与切换

完整 JS 插件用 `qualities` 声明默认档位，用 `track.data.qualities` 提供单曲的完整列表。省略单曲列表时，菜单使用插件的默认列表。每一项可以是字符串，也可以是包含 `id`、`name`、`priority` 和 `auto` 的对象。

洛雪的标准 `qualitys` 仍然有效。咚咚音乐还支持在各平台的 `sources[平台]` 中提供扩展字段 `qualities`。两个列表按 ID 合并，扩展字段中的名称、顺序和优先级优先。以下示例保留了传统脚本的取链方式。

~~~js
const source = {
  name: '示例曲库',
  type: 'music',
  actions: ['musicUrl'],
  qualitys: ['128k', '320k', 'flac', 'flac24bit']
}
if (lx.features?.musicUrlObject) {
  source.qualities = [
    ...source.qualitys,
    { id: 'studio', name: '录音室母带', priority: 50 },
    { id: 'spatial', name: '空间音效', auto: false }
  ]
}
~~~

- 手动选择时，原始 ID 传给洛雪的 `info.type` 或完整插件的 `getMediaSource(track, quality)`。ID 区分大小写，`auto` 留给播放器的“最高可用”。切换失败保留原音轨及此前的偏好。
- 数字越大，自动选择时越优先。传统的 128k、320k、flac、flac24bit 分别按 10、20、30、40 排序，未指定优先级的扩展档位按 0 处理。`auto: false` 仅供手动选择。完整插件未指定优先级和手动档时，自动选择仍传入 `null`。
- 配套曲库的 `types` 只描述常规档位。平台已声明的额外档位可手动尝试，菜单不会为每档发起请求。若提供了完整的 `data.qualities` 或 `lxMusicInfo.qualities`，仅列出该歌曲和脚本共同支持的档位。自动播放时扩展档取链失败，播放器最多再试一次普通档。
- 支持扩展的宿主会设置 `lx.features.musicUrlObject`。脚本可以返回 `{url, quality}`，其中 `quality` 为服务实际返回的档位 ID。缺少可靠信息时返回 URL 字符串，播放器使用解码信息。其他洛雪宿主仍需返回字符串。

## 发现页

发现页跟随侧栏选择的音源，展示真实排行榜，按原排名排列；「查看全部」使用同一榜单的分页接口。不会用关键词搜索模拟推荐。B 站读取当前音乐分区（rid=1003）的音乐热榜。洛雪配套曲库提供酷我、酷狗、网易云、QQ 音乐和咪咕的榜单。汽水及未实现 getCharts/getChart 的插件显示未提供排行榜，原有搜索或链接入口仍可用。

榜单结果只在内存缓存 10 分钟。返回首页时检查有效期；首页可见时每分钟检查一次，到期重新请求平台。榜单何时换歌由平台更新决定，不做随机打乱。每个音源分别记住所选榜单，切换音源会取消旧请求。

平台榜单 ID、数据结构和取图方式参考 [洛雪 musicSdk](https://github.com/lyswhut/lx-music-desktop/tree/84b463818107c13933505d937519f3554225f537/src/renderer/utils/musicSdk) 的 leaderboard.js / pic.js；酷狗使用仍可访问的 HTTPS 移动榜单接口，已验证的榜单 ID 包括 8888、74534、6666、52144。榜单歌曲进入现有的曲目、音质、歌词、高清封面和播放流程。
