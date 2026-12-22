# FeedPeek 哔哩哔哩插件

插件稳定标识为 `feedpeek.bilibili`，当前发布目录为 `bilibili-1.3.0`。此标识与旧开发版
`feedpeek.video-site` 不连续；旧版不会原位升级，需要卸载旧插件后重新安装、登录并添加来源。

此插件是由项目维护、需要用户手动安装的网站插件。更新列表解析逻辑由本仓库原有
`BiliWebDataProvider` / `BiliLegacyJsonMapper` 行为重新实现，没有复制来源未知的
第三方插件代码，也不包含站点图标、Logo、截图或其他品牌资产。

安装方式：打开 FeedPeek 的“设置 → 来源”，点击“从文件夹安装插件”，选择本
`bilibili-1.3.0` 文件夹。重新打开设置后，先在插件卡片中完成账户登录，再点击
“添加来源”。安装、登录本身都不会自动创建来源。

插件在 `plugin.json` 中声明了 `website`：`https://www.bilibili.com/`。安装此版本后，
插件及其来源详情页会显示“打开的网页”，主面板的“打开源网站”默认打开哔哩哔哩首页；
用户在设置中保存的网址优先于此默认值。仅直播间的兼容插件不显示该设置。

通知能力：更新和开播 Feed 的 `supportsNotifications` 为 `true`；历史记录和稍后再看为 `false`。
清单显式声明 `notifications.autoAddToCustom=false`，因此 B 站来源不会自动加入“自定义来源通知”列表；
仍可手动选择 UP 设置更新、开播通知。此声明只控制自动加入，不代表插件不支持通知。
宿主的来源通知列表恢复按阶段实施，完整行为以 FeedPeek 的通知实施文档为准。

### 查询与来源恢复（2026-10-01 本地修订）

- 关注列表按每页 50 人读取全部页，使用接口总数（存在时）确认结束并按 UID 去重；
  重复页、提前结束、达到 100 页上限或响应缺字段均返回错误，不把不完整名单当成“未关注”。
- 更新条目的 module_author.pub_ts 缺失或无效时保留当前时间作为兼容显示回退，并在 Metadata 写入 feedpeek.publishedAtReliable=false；有效时间戳不写该标记。Opus 摘要读取 major.opus.summary.text。
- 直播列表按每页 50 个房间读取；没有额外分页标记时按 B 站官方页面的短页结束规则处理。
  正常完整结果显式返回 `isComplete=true`；重复页或达到 100 页上限返回 `false`。
  任意页请求失败、房间状态未知/冲突、身份或响应结构无效均返回错误，宿主通知监控保留原在线状态。
- 错误码、必需的 data/列表、账户登录状态均经过校验；真实的空列表仍然有效。
  原有登录过期、风控、限流错误和取消传播保留，不缓存认证失败或空名单。
- `source.get/listFeeds` 从宿主授权的来源上下文恢复固定 Feed、凭据关联及配置，
  不要求当前插件运行环境先调用 `source.create`；删除来源幂等。
  宿主仍负责持久化来源名称，插件临时名称缓存不作为来源是否存在的依据。

直播分页依据：[B 站官方直播页脚本](https://s1.hdslb.com/bfs/static/fenice/home/client/home/assets/index.8ad399d8.js)
中 `GetWebList` 的 `page/page_size`、`data.rooms` 及短页终止逻辑（2026-10-01 核对）。
本修订尚未发布新版本；安装的插件不会自动读取源码变化，后续版本交付时需更新插件包。

当前已实现：

- `plugin.handshake`
- `plugin.getStatus`
- `feed.getUpdates`
- `feed.getMoreUpdates`
- archive、PGC 和 opus 更新条目映射
- opaque cursor、结构化站点错误和取消传播
- manifest 驱动登录、账户资料、历史记录和稍后再看
- `creator.getFollowing`
- `feed.getLive`
- `creator.getActions` / `creator.executeAction`

插件不会随 FeedPeek 应用包发布，也不会由应用自动安装。停用插件会停止加载和
刷新，但保留已创建的来源与本地缓存；卸载插件会清除该插件的来源、缓存和登录状态。
