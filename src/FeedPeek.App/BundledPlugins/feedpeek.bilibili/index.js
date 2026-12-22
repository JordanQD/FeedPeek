(() => {
  'use strict';

  const pluginId = 'feedpeek.bilibili';
  const updatesEndpoint = 'https://api.bilibili.com/x/polymer/web-dynamic/v1/feed/all';
  const historyEndpoint = 'https://api.bilibili.com/x/web-interface/history/cursor';
  const viewLaterEndpoint = 'https://api.bilibili.com/x/v2/history/toview';
  const accountProfileEndpoint = 'https://api.bilibili.com/x/web-interface/nav';
  const creatorCardEndpoint = 'https://api.bilibili.com/x/web-interface/card';
  const addViewLaterEndpoint = 'https://api.bilibili.com/x/v2/history/toview/add';
  const removeViewLaterEndpoint = 'https://api.bilibili.com/x/v2/history/toview/del';
  const followingsEndpoint = 'https://api.bilibili.com/x/relation/followings';
  const followingLiveEndpoint = 'https://api.live.bilibili.com/xlive/web-ucenter/v1/xfetter/GetWebList';
  const relationEndpoint = 'https://api.bilibili.com/x/relation';
  const modifyRelationEndpoint = 'https://api.bilibili.com/x/relation/modify';
  const browserUserAgent = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36';

  const feedDefinitions = Object.freeze([
    Object.freeze({ feedId: 'updates', displayName: '更新', kind: 'feed', supportsPaging: true, supportsNotifications: true }),
    Object.freeze({ feedId: 'history', displayName: '历史记录', kind: 'feed', supportsPaging: true, supportsNotifications: false }),
    Object.freeze({ feedId: 'viewLater', displayName: '稍后再看', kind: 'collection', supportsPaging: true, supportsNotifications: false }),
    Object.freeze({ feedId: 'live', displayName: '正在直播', kind: 'live', supportsPaging: false, supportsNotifications: true })
  ]);

  // Host-persisted contexts are authoritative. This cache only preserves a
  // display name within this realm; it is never evidence that a source exists.
  const sourceDefinitions = new Map();
  const listPageSize = 50;
  const maxListPages = 100;

  const isObject = value => value !== null && typeof value === 'object' && !Array.isArray(value);
  const objectOrEmpty = value => isObject(value) ? value : {};
  const arrayOrEmpty = value => Array.isArray(value) ? value : [];
  const text = value => {
    if (typeof value === 'string') return value.trim();
    if (typeof value === 'number' && Number.isFinite(value)) return String(value);
    return '';
  };

  const sourceContext = payload => {
    const context = objectOrEmpty(payload?.context);
    if (context.providerId !== pluginId || !text(context.sourceId)) {
      Host.raise('REQUEST_CONTEXT_INVALID', '来源上下文无效，必须包含非空 sourceId。');
    }
    return context;
  };

  const copyOptions = value => {
    if (!isObject(value)) return null;
    const options = {};
    for (const key of Object.keys(value)) {
      const option = text(value[key]);
      if (key && option) options[key] = option;
    }
    return Object.keys(options).length > 0 ? options : null;
  };

  const createSourceDefinition = (context, displayName, options) => ({
    providerId: pluginId,
    sourceId: text(context.sourceId),
    displayName: text(displayName) || '哔哩哔哩',
    credentialProfileId: text(context.credentialProfileId) || null,
    feeds: feedDefinitions.map(feed => ({ ...feed })),
    options: copyOptions(options) || copyOptions(context.options)
  });

  const getSourceDefinition = context => {
    const cached = sourceDefinitions.get(text(context.sourceId));
    return createSourceDefinition(context, cached?.displayName, context.options);
  };

  const createSource = payload => {
    const context = sourceContext(payload);
    const source = createSourceDefinition(context, payload?.displayName, payload?.options);
    sourceDefinitions.set(source.sourceId, { displayName: source.displayName });
    return source;
  };

  const getSource = payload => getSourceDefinition(sourceContext(payload));

  const listSourceFeeds = payload => ({
    sources: [getSourceDefinition(sourceContext(payload))]
  });

  const deleteSource = payload => {
    const context = sourceContext(payload);
    sourceDefinitions.delete(text(context.sourceId));
    return { deleted: true };
  };

  const integer = value => {
    if (typeof value === 'number' && Number.isFinite(value)) return Math.trunc(value);
    if (typeof value === 'string' && /^-?\d+$/.test(value.trim())) return Number.parseInt(value, 10);
    return 0;
  };

  const apiInteger = value => {
    if (typeof value === 'string' && /^-?\d+$/.test(value.trim())) value = Number(value);
    return typeof value === 'number' && Number.isSafeInteger(value) ? value : null;
  };

  const positiveApiInteger = value => {
    const parsed = apiInteger(value);
    return parsed !== null && parsed > 0 ? parsed : null;
  };

  const requireData = root => {
    if (!isObject(root.data)) Host.raise('SITE_RESPONSE_INVALID', '站点接口没有返回有效 data。');
    return root.data;
  };

  const requireList = (data, field) => {
    if (!Array.isArray(data[field])) Host.raise('SITE_RESPONSE_INVALID', `站点接口没有返回有效 ${field} 列表。`);
    return data[field];
  };

  const parseCreatorInput = value => {
    const input = text(value);
    if (!input) Host.raise('CREATOR_INPUT_INVALID', '作者 UID 或空间链接不能为空。');

    if (/^\d+$/.test(input)) {
      const creatorKey = positiveApiInteger(input);
      if (creatorKey === null) Host.raise('CREATOR_INPUT_INVALID', '作者 UID 无效。');
      return String(creatorKey);
    }

    const looksLikeUrl = /^https?:\/\//i.test(input)
      || input.includes('/')
      || input.includes('.');
    if (!looksLikeUrl) Host.raise('CREATOR_INPUT_INVALID', '作者 UID 或空间链接无效。');

    const urlMatch = input.match(/^(?:(https?):\/\/)?([^/?#]+)(\/[^?#]*)?(?:[?#].*)?$/i);
    if (!urlMatch) Host.raise('CREATOR_INPUT_INVALID', '作者空间链接无效。');
    const protocol = text(urlMatch[1]).toLowerCase();
    const authority = text(urlMatch[2]).toLowerCase();
    if ((protocol && protocol !== 'https' && protocol !== 'http')
      || authority !== 'space.bilibili.com') {
      Host.raise('CREATOR_INPUT_UNSUPPORTED', '链接必须属于 space.bilibili.com。');
    }

    let pathname;
    try {
      pathname = decodeURIComponent(urlMatch[3] || '/');
    } catch {
      Host.raise('CREATOR_INPUT_INVALID', '作者空间链接无效。');
    }
    const pathMatch = pathname.match(/^\/(\d+)(?:\/|$)/);
    if (!pathMatch) Host.raise('CREATOR_INPUT_INVALID', '作者空间链接缺少有效 UID。');
    const creatorKey = positiveApiInteger(pathMatch[1]);
    if (creatorKey === null) Host.raise('CREATOR_INPUT_INVALID', '作者 UID 无效。');
    return String(creatorKey);
  };

  const apiFlag = value => {
    if (typeof value === 'boolean') return value;
    const flag = apiInteger(value);
    if (flag === 0 || flag === 1) return flag === 1;
    Host.raise('SITE_RESPONSE_INVALID', '站点接口返回了无效分页标记。');
  };

  const count = value => integer(isObject(value) ? value.count : value);

  const normalizeUrl = value => {
    const url = text(value);
    if (!url) return null;
    if (url.startsWith('//')) return `https:${url}`;
    if (url.startsWith('/')) return `https://www.bilibili.com${url}`;
    return /^https?:\/\//i.test(url) ? url : null;
  };

  const extractBvid = value => {
    const match = text(value).match(/\/video\/(BV[0-9A-Za-z]+)/i);
    return match ? match[1] : '';
  };

  const extractAid = value => {
    const match = text(value).match(/\/av(\d+)/i);
    return match ? integer(match[1]) : 0;
  };

  const publishedAtResult = value => {
    const seconds = integer(value);
    if (seconds <= 0) return { value: Host.clock.now(), reliable: false };
    const date = new Date(seconds * 1000);
    return Number.isNaN(date.getTime())
      ? { value: Host.clock.now(), reliable: false }
      : { value: date.toISOString(), reliable: true };
  };

  const publishedAt = value => publishedAtResult(value).value;

  const formatDuration = value => {
    const seconds = Math.max(0, integer(value));
    const hours = Math.floor(seconds / 3600);
    const minutes = Math.floor((seconds % 3600) / 60);
    const remainder = seconds % 60;
    return hours > 0
      ? `${hours}:${String(minutes).padStart(2, '0')}:${String(remainder).padStart(2, '0')}`
      : `${String(minutes).padStart(2, '0')}:${String(remainder).padStart(2, '0')}`;
  };

  const formatProgress = (progress, duration) => {
    const total = Math.max(0, integer(duration));
    const current = Math.max(0, integer(progress));
    if (total <= 0) return null;
    if (current <= 0) return `未观看 · 共 ${formatDuration(total)}`;
    return `已观看 ${formatDuration(Math.min(current, total))} / ${formatDuration(total)}`;
  };

  const requestJson = async options => {
    const response = await Host.http.request({
      ...options,
      headers: {
        'User-Agent': browserUserAgent,
        'Accept': 'application/json, text/plain, */*',
        'Accept-Language': 'zh-CN,zh;q=0.9,en;q=0.8',
        'Referer': 'https://www.bilibili.com/',
        'Origin': 'https://www.bilibili.com',
        ...(options.headers || {})
      },
      timeoutMs: 15000,
      maxResponseBytes: 4194304
    });
    if (response.status < 200 || response.status >= 300) {
      const retryable = response.status === 429 || response.status >= 500;
      Host.raise(
        response.status === 401 ? 'AUTH_EXPIRED' : 'SITE_HTTP_ERROR',
        `站点接口 HTTP ${response.status}`,
        { retryable }
      );
    }
    if (response.bodyEncoding !== 'utf8') {
      Host.raise('SITE_RESPONSE_INVALID', '站点接口没有返回 JSON 文本。');
    }

    let root;
    try {
      root = JSON.parse(response.body);
    } catch {
      Host.raise('SITE_RESPONSE_INVALID', '站点接口返回了无效 JSON。');
    }
    if (!isObject(root)) Host.raise('SITE_RESPONSE_INVALID', '站点接口响应结构无效。');
    mapApiError(root);
    return root;
  };

  const mapItem = rawItem => {
    const item = objectOrEmpty(rawItem);
    const modules = objectOrEmpty(item.modules);
    const dynamicModule = objectOrEmpty(modules.module_dynamic);
    const major = objectOrEmpty(dynamicModule.major);

    let video = null;
    let isOpus = false;
    if (isObject(major.archive)) video = major.archive;
    else if (isObject(major.pgc)) video = major.pgc;
    else if (isObject(major.opus)) {
      video = major.opus;
      isOpus = true;
    }
    if (!video) return null;

    let url = normalizeUrl(video.jump_url);
    let bvid = text(video.bvid);
    if (!bvid && url) bvid = extractBvid(url);
    let aid = integer(video.aid);
    if (aid <= 0 && isOpus && url) aid = extractAid(url);

    const itemId = bvid || (aid > 0 ? String(aid) : '');
    const title = text(video.title);
    if (!itemId || !title) return null;

    let imageUrl = normalizeUrl(video.cover);
    if (!imageUrl && isOpus) {
      for (const picture of arrayOrEmpty(video.pics)) {
        imageUrl = normalizeUrl(objectOrEmpty(picture).url);
        if (imageUrl) break;
      }
    }

    if (!url) {
      url = bvid
        ? `https://www.bilibili.com/video/${bvid}`
        : `https://www.bilibili.com/av${aid}`;
    }

    const author = objectOrEmpty(modules.module_author);
    const creatorKey = integer(author.mid) > 0 ? String(integer(author.mid)) : null;
    const authorName = text(author.name);
    if (!authorName) return null;

    const moduleStat = objectOrEmpty(modules.module_stat);
    const videoStat = objectOrEmpty(video.stat);
    const likeCount = count(moduleStat.like) || integer(videoStat.like);
    const commentCount = count(moduleStat.comment) || integer(videoStat.reply);
    const metadata = {};
    if (aid > 0) metadata.aid = String(aid);
    if (bvid) metadata.bvid = bvid;
    metadata.likeCount = String(likeCount);
    metadata.commentCount = String(commentCount);
    const publication = publishedAtResult(author.pub_ts);
    if (!publication.reliable) metadata['feedpeek.publishedAtReliable'] = 'false';

    return {
      itemId,
      title,
      url,
      authorName,
      publishedAt: publication.value,
      creatorKey,
      authorUrl: creatorKey ? `https://space.bilibili.com/${creatorKey}` : null,
      summary: text(video.desc) || text(objectOrEmpty(video.summary).text) || null,
      imageUrl,
      authorImageUrl: normalizeUrl(author.face),
      durationText: text(video.duration_text) || null,
      metadata
    };
  };

  const mapApiError = root => {
    const code = apiInteger(root.code);
    if (code === null) Host.raise('SITE_RESPONSE_INVALID', '站点接口没有返回有效错误码。');
    if (code === 0) return;
    const message = text(root.message) || `站点接口返回错误：${code}`;
    if (code === -101) Host.raise('AUTH_EXPIRED', message);
    if (code === -111) Host.raise('CSRF_INVALID', message);
    if (code === -352 || code === -412) Host.raise('SITE_RISK_CONTROL', message, { retryable: true });
    if (code === -509) Host.raise('SITE_RATE_LIMITED', message, { retryable: true });
    Host.raise('SITE_API_ERROR', `${message} (${code})`);
  };

  const mapHistoryItem = rawItem => {
    const item = objectOrEmpty(rawItem);
    const history = objectOrEmpty(item.history);
    if (text(history.business) && text(history.business).toLowerCase() !== 'archive') return null;
    const bvid = text(history.bvid);
    const aid = integer(history.oid) || integer(item.aid);
    const itemId = bvid || (aid > 0 ? String(aid) : '');
    const title = text(item.title);
    if (!itemId || !title) return null;
    const creatorKey = integer(item.author_mid) > 0 ? String(integer(item.author_mid)) : null;
    const url = normalizeUrl(item.uri)
      || (bvid ? `https://www.bilibili.com/video/${bvid}` : `https://www.bilibili.com/av${aid}`);
    const duration = integer(item.duration);
    const page = integer(history.page);
    const videos = integer(item.videos);
    const metadata = { aid: String(aid) };
    if (bvid) metadata.bvid = bvid;
    if (page > 0) metadata.page = String(page);
    if (videos > 0) metadata.videoCount = String(videos);
    return {
      itemId,
      title,
      url,
      authorName: text(item.author_name) || '未知作者',
      publishedAt: publishedAt(item.view_at),
      creatorKey,
      authorUrl: creatorKey ? `https://space.bilibili.com/${creatorKey}` : null,
      summary: formatProgress(item.progress, duration),
      imageUrl: normalizeUrl(item.cover),
      authorImageUrl: normalizeUrl(item.author_face),
      durationText: duration > 0 ? formatDuration(duration) : null,
      metadata
    };
  };

  const mapViewLaterItem = rawItem => {
    const item = objectOrEmpty(rawItem);
    const owner = objectOrEmpty(item.owner);
    const bvid = text(item.bvid);
    const aid = integer(item.aid);
    const itemId = bvid || (aid > 0 ? String(aid) : '');
    const title = text(item.title);
    if (!itemId || !title) return null;
    const creatorKey = integer(owner.mid) > 0 ? String(integer(owner.mid)) : null;
    const duration = integer(item.duration);
    const metadata = { aid: String(aid) };
    if (bvid) metadata.bvid = bvid;
    return {
      itemId,
      title,
      url: normalizeUrl(item.redirect_url)
        || (bvid ? `https://www.bilibili.com/video/${bvid}` : `https://www.bilibili.com/av${aid}`),
      authorName: text(owner.name) || '未知作者',
      publishedAt: publishedAt(item.add_at),
      creatorKey,
      authorUrl: creatorKey ? `https://space.bilibili.com/${creatorKey}` : null,
      summary: formatProgress(item.progress, duration),
      imageUrl: normalizeUrl(item.pic),
      authorImageUrl: normalizeUrl(owner.face),
      durationText: duration > 0 ? formatDuration(duration) : null,
      metadata
    };
  };

  const uniqueMappedItems = (rawItems, mapper) => {
    const items = [];
    const itemIds = new Set();
    for (const rawItem of arrayOrEmpty(rawItems)) {
      const item = mapper(rawItem);
      if (item === null || itemIds.has(item.itemId)) continue;
      itemIds.add(item.itemId);
      items.push(item);
    }
    return items;
  };

  const requireContext = (payload, feedId) => {
    const context = objectOrEmpty(payload?.context);
    if (context.providerId !== pluginId || context.feedId !== feedId) {
      Host.raise('REQUEST_CONTEXT_INVALID', '请求的插件上下文无效。');
    }
    return context;
  };

  const loadHistory = async payload => {
    requireContext(payload, 'history');
    const cursor = text(payload?.cursor);
    const parts = cursor ? cursor.split(':') : [];
    const max = parts.length === 2 ? integer(parts[0]) : 0;
    const viewAt = parts.length === 2 ? integer(parts[1]) : 0;
    if (cursor && (max <= 0 || viewAt < 0)) Host.raise('CURSOR_INVALID', '历史记录游标无效。');
    const pageSize = Math.max(1, Math.min(30, integer(payload?.pageSize) || 20));
    const root = await requestJson({
      url: `${historyEndpoint}?max=${max}&view_at=${viewAt}&business=archive&ps=${pageSize}`,
      method: 'GET'
    });
    const data = requireData(root);
    const items = uniqueMappedItems(requireList(data, 'list'), mapHistoryItem);
    const next = objectOrEmpty(data.cursor);
    const nextMax = integer(next.max);
    const nextViewAt = integer(next.view_at);
    const hasMore = (Boolean(data.has_more) || Boolean(next.has_more)
      || (items.length > 0 && nextMax > 0 && nextMax !== max)) && nextMax > 0;
    return {
      items,
      nextCursor: hasMore ? `${nextMax}:${nextViewAt}` : null,
      hasMore
    };
  };

  const loadViewLater = async payload => {
    requireContext(payload, 'viewLater');
    const cursor = text(payload?.cursor);
    const parts = cursor ? cursor.split(':') : [];
    const pageNumber = cursor ? integer(parts[0]) : 1;
    const loadedCount = cursor && parts.length === 2 ? integer(parts[1]) : 0;
    if (pageNumber <= 0 || loadedCount < 0) Host.raise('CURSOR_INVALID', '稍后再看游标无效。');
    const pageSize = Math.max(1, Math.min(30, integer(payload?.pageSize) || 20));
    const root = await requestJson({
      url: `${viewLaterEndpoint}?pn=${pageNumber}&ps=${pageSize}`,
      method: 'GET'
    });
    const data = requireData(root);
    const rawItems = requireList(data, 'list');
    const items = uniqueMappedItems(rawItems, mapViewLaterItem);
    const nextLoadedCount = loadedCount + rawItems.length;
    const totalCount = apiInteger(data.count);
    if (totalCount === null || totalCount < 0) Host.raise('SITE_RESPONSE_INVALID', '稍后再看总数无效。');
    const hasMore = rawItems.length > 0 && nextLoadedCount < totalCount;
    return {
      items,
      nextCursor: hasMore ? `${pageNumber + 1}:${nextLoadedCount}` : null,
      hasMore
    };
  };

  const getItemActions = payload => {
    const context = objectOrEmpty(payload?.context);
    if (context.providerId !== pluginId) Host.raise('REQUEST_CONTEXT_INVALID', '条目操作上下文无效。');
    const metadata = objectOrEmpty(payload?.metadata);
    const aid = integer(metadata.aid);
    if (aid <= 0) return [];
    const common = { aid: String(aid) };
    return [
      {
        actionId: 'viewLater.add',
        localizationKey: null,
        fallbackText: '添加到稍后再看',
        iconSemantic: 'save',
        dangerLevel: 'none',
        requiresConfirmation: false,
        isRepeatable: false,
        payload: common
      },
      {
        actionId: 'viewLater.remove',
        localizationKey: null,
        fallbackText: '从稍后再看移除',
        iconSemantic: 'remove',
        dangerLevel: 'none',
        requiresConfirmation: false,
        isRepeatable: false,
        payload: common
      }
    ];
  };

  const executeItemAction = async payload => {
    const context = objectOrEmpty(payload?.context);
    if (context.providerId !== pluginId || !text(context.credentialProfileId)) {
      Host.raise('REQUEST_CONTEXT_INVALID', '条目操作上下文无效。');
    }
    const actionId = text(payload?.actionId);
    if (actionId !== 'viewLater.add' && actionId !== 'viewLater.remove') {
      Host.raise('ACTION_UNSUPPORTED', '不支持的条目操作。');
    }
    const aid = integer(objectOrEmpty(payload?.payload).aid);
    if (aid <= 0) Host.raise('ACTION_PAYLOAD_INVALID', '当前条目缺少 avid。');
    const secret = await Host.credentials.getOpaqueSecret({
      credentialProfileId: context.credentialProfileId,
      name: 'bili_jct'
    });
    const csrf = text(secret?.value);
    if (!csrf) Host.raise('CSRF_MISSING', '登录状态中缺少 bili_jct。');
    await requestJson({
      url: actionId === 'viewLater.add' ? addViewLaterEndpoint : removeViewLaterEndpoint,
      method: 'POST',
      headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
      body: `aid=${encodeURIComponent(String(aid))}&csrf=${encodeURIComponent(csrf)}`,
      bodyEncoding: 'utf8'
    });
    return { completed: 'true', isSaved: actionId === 'viewLater.add' ? 'true' : 'false' };
  };

  const getAccountProfile = async payload => {
    const context = objectOrEmpty(payload?.context || payload);
    if (context.providerId !== pluginId || !text(context.credentialProfileId)) {
      Host.raise('REQUEST_CONTEXT_INVALID', '账户资料上下文无效。');
    }
    const root = await requestJson({
      url: accountProfileEndpoint,
      method: 'GET'
    });
    const data = requireData(root);
    if (typeof data.isLogin !== 'boolean') Host.raise('SITE_RESPONSE_INVALID', '账户登录状态无效。');
    if (!data.isLogin) Host.raise('AUTH_EXPIRED', '登录状态已失效。');
    const accountId = text(data.mid);
    const displayName = text(data.uname);
    if (!/^\d+$/.test(accountId) || /^0+$/.test(accountId) || !displayName) {
      Host.raise('SITE_RESPONSE_INVALID', '站点没有返回有效账户资料。');
    }
    return {
      accountId,
      displayName,
      avatarUrl: normalizeUrl(data.face),
      profileUrl: `https://space.bilibili.com/${accountId}`,
      metadata: null
    };
  };

  const resolveCreator = async payload => {
    const context = objectOrEmpty(payload?.context || payload);
    if (context.providerId !== pluginId || !text(context.credentialProfileId)) {
      Host.raise('REQUEST_CONTEXT_INVALID', '作者解析上下文无效。');
    }
    const creatorKey = parseCreatorInput(payload?.input);
    await getAccountProfile(context);
    const cardRoot = await requestJson({
      url: `${creatorCardEndpoint}?mid=${encodeURIComponent(creatorKey)}`,
      method: 'GET'
    });
    const data = requireData(cardRoot);
    const card = data.card;
    if (!isObject(card)) Host.raise('SITE_RESPONSE_INVALID', '作者资料缺少 card。');
    const resolvedKey = text(card.mid);
    const displayName = text(card.name) || text(card.uname);
    if (!/^\d+$/.test(resolvedKey)
      || /^0+$/.test(resolvedKey)
      || resolvedKey !== creatorKey
      || !displayName) {
      Host.raise('SITE_RESPONSE_INVALID', '作者资料字段无效。');
    }

    const relationRoot = await requestJson({
      url: `${relationEndpoint}?fid=${encodeURIComponent(creatorKey)}`,
      method: 'GET'
    });
    const relation = requireData(relationRoot);
    const relationAttribute = apiInteger(relation.attribute);
    if (![0, 1, 2, 6, 128].includes(relationAttribute)) {
      Host.raise('SITE_RESPONSE_INVALID', '作者关注关系无效。');
    }
    if (relation.special !== undefined && ![0, 1].includes(apiInteger(relation.special))) {
      Host.raise('SITE_RESPONSE_INVALID', '作者特别关注关系无效。');
    }
    const followState = relationAttribute === 2 || relationAttribute === 6
      ? 'followed'
      : relationAttribute === 1 ? 'unknown' : 'notFollowed';
    return {
      creator: {
        creatorKey,
        displayName,
        profileUrl: `https://space.bilibili.com/${creatorKey}`,
        avatarUrl: normalizeUrl(card.face),
        supportedNotificationKinds: ['video', 'live'],
        metadata: null
      },
      followState
    };
  };

  const loadFollowing = async payload => {
    const context = objectOrEmpty(payload?.context || payload);
    if (context.providerId !== pluginId || !text(context.credentialProfileId)) {
      Host.raise('REQUEST_CONTEXT_INVALID', '关注列表上下文无效。');
    }
    const profile = await getAccountProfile(context);
    const creators = [];
    const keys = new Set();
    for (let page = 1; page <= maxListPages; page++) {
      const root = await requestJson({
        url: `${followingsEndpoint}?vmid=${encodeURIComponent(profile.accountId)}&pn=${page}&ps=${listPageSize}&order=desc&order_type=attention`,
        method: 'GET'
      });
      const data = requireData(root);
      const list = requireList(data, 'list');
      if (list.length > listPageSize) Host.raise('SITE_RESPONSE_INVALID', '关注分页超过请求的页大小。');
      const total = data.total === undefined ? null : apiInteger(data.total);
      if (data.total !== undefined && (total === null || total < 0)) {
        Host.raise('SITE_RESPONSE_INVALID', '关注总数无效。');
      }
      const previousCount = keys.size;
      for (const raw of list) {
        const item = objectOrEmpty(raw);
        const creatorKey = text(item.mid);
        const displayName = text(item.uname);
        if (!/^\d+$/.test(creatorKey) || /^0+$/.test(creatorKey) || !displayName) {
          Host.raise('SITE_RESPONSE_INVALID', '关注列表包含无效作者。');
        }
        if (keys.has(creatorKey)) continue;
        keys.add(creatorKey);
        creators.push({
          creatorKey,
          displayName,
          profileUrl: `https://space.bilibili.com/${creatorKey}`,
          avatarUrl: normalizeUrl(item.face),
          supportedNotificationKinds: ['video', 'live'],
          metadata: null
        });
      }
      if (list.length > 0 && keys.size === previousCount) {
        Host.raise('SITE_RESPONSE_INVALID', '关注分页没有取得新作者，名单不完整。');
      }
      if (total !== null) {
        if (total < keys.size) Host.raise('SITE_RESPONSE_INVALID', '关注总数与名单不一致。');
        if (keys.size >= total) return { creators, isComplete: true };
        if (list.length === 0) Host.raise('SITE_RESPONSE_INVALID', '关注分页提前结束，名单不完整。');
      } else if (list.length < listPageSize) {
        return { creators, isComplete: true };
      }
    }
    Host.raise('SITE_RESPONSE_INVALID', '关注分页超过查询上限，名单不完整。', { retryable: true });
  };

  const mapLiveRoom = raw => {
    if (!isObject(raw)) Host.raise('SITE_RESPONSE_INVALID', '直播列表包含无效房间。');
    const item = raw;
    const room = objectOrEmpty(item.room_info);
    const user = isObject(item.uinfo) ? item.uinfo : objectOrEmpty(item.user);
    let status = null;
    const liveFields = [[item, 'live_status'], [room, 'live_status']];
    const fields = liveFields.some(([object, field]) => Object.prototype.hasOwnProperty.call(object, field))
      ? liveFields : [[item, 'status'], [room, 'status']];
    for (const [object, field] of fields) {
      if (!Object.prototype.hasOwnProperty.call(object, field)) continue;
      const candidate = apiInteger(object[field]);
      if (candidate === null || ![0, 1, 2].includes(candidate) || (status !== null && status !== candidate)) {
        Host.raise('SITE_RESPONSE_INVALID', '直播间状态无效。');
      }
      status = candidate;
    }
    for (const object of [item, room]) {
      for (const field of ['is_live', 'is_living']) {
        if (!Object.prototype.hasOwnProperty.call(object, field)) continue;
        if (typeof object[field] !== 'boolean'
          || (status !== null && (status === 1) !== object[field])) {
          Host.raise('SITE_RESPONSE_INVALID', '直播间状态冲突或无效。');
        }
        if (status === null) status = object[field] ? 1 : 0;
      }
    }
    if (status === null) Host.raise('SITE_RESPONSE_INVALID', '直播间缺少可确认的直播状态。');
    const roomId = apiInteger(item.room_id) || apiInteger(room.room_id) || apiInteger(item.roomid) || apiInteger(room.roomid) || apiInteger(item.id) || apiInteger(room.id);
    const creatorKey = text(item.uid) || text(user.uid) || text(item.mid) || text(user.mid) || text(item.uname_mid);
    const displayName = text(item.uname) || text(user.uname) || text(item.name) || text(user.name) || text(item.username);
    if (roomId <= 0 || !Number.isSafeInteger(roomId) || !/^\d+$/.test(creatorKey) || /^0+$/.test(creatorKey) || !displayName) {
      Host.raise('SITE_RESPONSE_INVALID', '直播列表包含无效房间身份。');
    }
    return {
      identity: `${creatorKey}:${roomId}:${status}`,
      creatorKey,
      item: status === 1 ? {
        creatorKey,
        displayName,
        url: `https://live.bilibili.com/${roomId}`,
        title: text(item.title) || text(room.title) || text(item.room_title) || text(room.room_title) || null,
        avatarUrl: normalizeUrl(item.face) || normalizeUrl(user.face) || normalizeUrl(item.uface) || normalizeUrl(user.uface) || normalizeUrl(item.avatar) || normalizeUrl(user.avatar),
        coverUrl: normalizeUrl(item.cover) || normalizeUrl(room.cover) || normalizeUrl(item.room_cover) || normalizeUrl(room.room_cover),
        viewerCount: integer(item.online) || integer(room.online) || null,
        startedAt: null,
        metadata: { roomId: String(roomId) }
      } : null
    };
  };

  const loadLive = async payload => {
    const context = objectOrEmpty(payload?.context || payload);
    if (context.providerId !== pluginId || context.feedId !== 'live' || !text(context.credentialProfileId)) {
      Host.raise('REQUEST_CONTEXT_INVALID', '直播列表上下文无效。');
    }
    const items = [];
    const keys = new Set();
    const observed = new Set();
    for (let page = 1; page <= maxListPages; page++) {
      // The official live page consumes data.rooms and ends on a short page.
      const root = await requestJson({
        url: `${followingLiveEndpoint}?page=${page}&page_size=${listPageSize}`,
        method: 'GET'
      });
      const data = requireData(root);
      const field = ['rooms', 'list', 'items'].find(name => Object.prototype.hasOwnProperty.call(data, name));
      if (!field) Host.raise('SITE_RESPONSE_INVALID', '直播列表字段缺失。');
      const rawItems = requireList(data, field);
      if (rawItems.length > listPageSize) Host.raise('SITE_RESPONSE_INVALID', '直播分页超过请求的页大小。');
      const previousCount = observed.size;
      for (const raw of rawItems) {
        const mapped = mapLiveRoom(raw);
        observed.add(mapped.identity);
        if (!mapped.item || keys.has(mapped.creatorKey)) continue;
        keys.add(mapped.creatorKey);
        items.push(mapped.item);
      }
      if (rawItems.length > 0 && observed.size === previousCount) {
        return { items, isComplete: false };
      }
      const hasMore = data.has_more === undefined ? rawItems.length >= listPageSize : apiFlag(data.has_more);
      if (!hasMore) return { items, isComplete: true };
      if (rawItems.length === 0) return { items, isComplete: false };
    }
    return { items, isComplete: false };
  };

  const isFollowed = data => {
    const relation = objectOrEmpty(data);
    const attribute = integer(relation.attribute);
    return integer(relation.special) === 1 || attribute === 2 || attribute === 6;
  };

  const getCreatorActions = async payload => {
    const context = objectOrEmpty(payload?.context);
    const creatorKey = text(payload?.creatorKey);
    if (context.providerId !== pluginId || !text(context.credentialProfileId) || !creatorKey) {
      Host.raise('REQUEST_CONTEXT_INVALID', '作者操作上下文无效。');
    }
    const root = await requestJson({
      url: `${relationEndpoint}?fid=${encodeURIComponent(creatorKey)}`,
      method: 'GET'
    });
    const data = requireData(root);
    if (apiInteger(data.attribute) === null) Host.raise('SITE_RESPONSE_INVALID', '作者关注关系无效。');
    const followed = isFollowed(data);
    return [{
      actionId: followed ? 'creator.unfollow' : 'creator.follow',
      localizationKey: null,
      fallbackText: followed ? '取消关注' : '关注',
      iconSemantic: followed ? 'unfollow' : 'follow',
      dangerLevel: 'none',
      requiresConfirmation: false,
      isRepeatable: false,
      payload: null
    }];
  };

  const executeCreatorAction = async payload => {
    const context = objectOrEmpty(payload?.context);
    const creatorKey = text(payload?.creatorKey);
    const actionId = text(payload?.actionId);
    if (context.providerId !== pluginId || !text(context.credentialProfileId) || !creatorKey) {
      Host.raise('REQUEST_CONTEXT_INVALID', '作者操作上下文无效。');
    }
    if (actionId !== 'creator.follow' && actionId !== 'creator.unfollow') {
      Host.raise('ACTION_UNSUPPORTED', '不支持的作者操作。');
    }
    const secret = await Host.credentials.getOpaqueSecret({
      credentialProfileId: context.credentialProfileId,
      name: 'bili_jct'
    });
    const csrf = text(secret?.value);
    if (!csrf) Host.raise('CSRF_MISSING', '登录状态中缺少 bili_jct。');
    await requestJson({
      url: modifyRelationEndpoint,
      method: 'POST',
      headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
      body: `fid=${encodeURIComponent(creatorKey)}&act=${actionId === 'creator.follow' ? '1' : '2'}&csrf=${encodeURIComponent(csrf)}`,
      bodyEncoding: 'utf8'
    });
    return { completed: 'true', isFollowed: actionId === 'creator.follow' ? 'true' : 'false' };
  };

  const validateAuthentication = async payload => {
    const context = objectOrEmpty(payload?.context || payload);
    const profile = await getAccountProfile(context);
    return { state: 'authenticated', profile, message: null };
  };

  const loadUpdates = async payload => {
    const context = objectOrEmpty(payload?.context);
    if (context.providerId !== pluginId || context.feedId !== 'updates') {
      Host.raise('REQUEST_CONTEXT_INVALID', '更新请求的插件上下文无效。');
    }

    const cursor = text(payload?.cursor);
    const url = cursor
      ? `${updatesEndpoint}?type=video&timezone_offset=-480&offset=${encodeURIComponent(cursor)}`
      : `${updatesEndpoint}?type=video&timezone_offset=-480`;
    const root = await requestJson({
      url,
      method: 'GET'
    });
    const data = requireData(root);
    const items = uniqueMappedItems(requireList(data, 'items'), mapItem);
    const nextCursor = text(data.offset);
    const hasMore = apiFlag(data.has_more);
    if (hasMore && !nextCursor) Host.raise('SITE_RESPONSE_INVALID', '更新分页缺少下一页游标。');
    return {
      items,
      nextCursor: hasMore ? nextCursor : null,
      hasMore
    };
  };

  globalThis.FeedPeekPlugin = Object.freeze({
    apiVersion: 1,
    async handle(request) {
      switch (request.method) {
        case 'plugin.handshake':
          return {
            providerId: pluginId,
            apiVersion: 1,
            capabilities: ['feed.updates', 'account.auth', 'account.profile', 'account.history', 'collection.viewLater', 'item.actions', 'creator.following', 'creator.resolve', 'creator.actions', 'feed.live', 'source.configuration']
          };
        case 'plugin.getStatus':
          return { state: 'ready', message: null, details: null };
        case 'auth.begin':
          return { state: 'webviewRequired', data: null };
        case 'auth.complete':
          return validateAuthentication(request.payload);
        case 'auth.validate':
          return validateAuthentication(request.payload);
        case 'auth.clear':
          return { state: 'signedOut', profile: null, message: null };
        case 'source.create':
          return createSource(request.payload);
        case 'source.get':
          return getSource(request.payload);
        case 'source.listFeeds':
          return listSourceFeeds(request.payload);
        case 'source.delete':
          return deleteSource(request.payload);
        case 'feed.getUpdates':
          if (text(request.payload?.cursor)) Host.raise('CURSOR_UNEXPECTED', '首次更新请求不能携带游标。');
          return loadUpdates(request.payload);
        case 'feed.getMoreUpdates':
          if (!text(request.payload?.cursor)) Host.raise('CURSOR_REQUIRED', '加载更多更新需要游标。');
          return loadUpdates(request.payload);
        case 'account.getHistory':
          if (text(request.payload?.cursor)) Host.raise('CURSOR_UNEXPECTED', '首次历史记录请求不能携带游标。');
          return loadHistory(request.payload);
        case 'account.getMoreHistory':
          if (!text(request.payload?.cursor)) Host.raise('CURSOR_REQUIRED', '加载更多历史记录需要游标。');
          return loadHistory(request.payload);
        case 'account.getProfile':
          return getAccountProfile(request.payload);
        case 'creator.resolve':
          return resolveCreator(request.payload);
        case 'collection.getViewLater':
          if (text(request.payload?.cursor)) Host.raise('CURSOR_UNEXPECTED', '首次稍后再看请求不能携带游标。');
          return loadViewLater(request.payload);
        case 'collection.getMoreViewLater':
          if (!text(request.payload?.cursor)) Host.raise('CURSOR_REQUIRED', '加载更多稍后再看需要游标。');
          return loadViewLater(request.payload);
        case 'item.getActions':
          return getItemActions(request.payload);
        case 'item.executeAction':
          return executeItemAction(request.payload);
        case 'creator.getFollowing':
          return loadFollowing(request.payload);
        case 'feed.getLive':
          return loadLive(request.payload);
        case 'creator.getActions':
          return getCreatorActions(request.payload);
        case 'creator.executeAction':
          return executeCreatorAction(request.payload);
        default:
          Host.raise('UNSUPPORTED', `Unsupported method: ${request.method}`, {
            context: { method: request.method }
          });
      }
    }
  });
})();
