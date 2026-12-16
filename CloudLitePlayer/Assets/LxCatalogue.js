const entities = { '&nbsp;': ' ', '&amp;': '&', '&quot;': '"', '&#39;': "'", '&lt;': '<', '&gt;': '>' };
const qualityFormats = [
    { type: 'flac', formats: ['ALFLAC', 'FLAC'] },
    { type: '320k', formats: ['MP3H'] },
    { type: '128k', formats: ['MP3128'] }
];

function text(value) {
    return String(value ?? '').replace(/&(?:nbsp|amp|quot|#39|lt|gt);/g, entity => entities[entity]).trim();
}

function artwork(row) {
    const path = String(row.web_albumpic_short || row.web_artistpic_short || '');
    if (!/^\d+\/[a-z0-9/]+\.(?:jpg|png|webp)$/i.test(path)) return '';
    const asset = row.web_albumpic_short ? 'albumcover' : 'starheads';
    return `https://img4.kuwo.cn/star/${asset}/${path}`;
}

function parseCatalogue(body) {
    if (typeof body !== 'string') return body;
    // This endpoint sometimes uses single-quoted strings. Normalize quoted tokens before parsing JSON.
    const normalized = body.replace(/"(?:\\[\s\S]|[^"\\])*"|'(?:\\[\s\S]|[^'\\])*'/g, token => {
        if (token[0] === '"') return token;
        const value = token.slice(1, -1).replace(/\\[\s\S]|"/g, sequence =>
            sequence === "\\'" ? "'" : sequence === '"' ? '\\"' : sequence);
        return '"' + value + '"';
    });
    try { return JSON.parse(normalized); } catch { return null; }
}

function kuwoTrack(row) {
    const id = /^MUSIC_(\d+)$/.exec(String(row.MUSICRID))?.[1];
    const title = text(row.SONGNAME);
    if (!id || !title) return null;
    const artist = text(row.ARTIST).replace(/\\+u0026/gi, '&').split('&').map(name => name.trim()).filter(Boolean).join('、');
    const album = text(row.ALBUM);
    const duration = Math.max(0, Number(row.DURATION) || 0);
    const interval = `${String(Math.floor(duration / 60)).padStart(2, '0')}:${String(Math.floor(duration % 60)).padStart(2, '0')}`;
    const formats = String(row.FORMATS || '').split('|');
    const types = qualityFormats.filter(quality => quality.formats.some(format => formats.includes(format)))
        .map(({ type }) => ({ type }));
    const hires = /(?:^|;)level:\w+,bitrate:4000,format:\w+,size:([\w.]+)/.exec(row.N_MINFO || '');
    if (hires) types.unshift({ type: 'flac24bit', size: hires[1] });
    return {
        id, title, artist, album, duration, artwork: artwork(row),
        data: {
            lxSource: 'kw',
            lxMusicInfo: { songmid: id, name: title, singer: artist, albumId: text(row.ALBUMID), albumName: album, interval, types }
        }
    };
}

const singers = rows => (Array.isArray(rows) ? rows : []).map(row => text(row.name)).filter(Boolean).join('、');
const qualities = (...entries) => entries.filter(entry => entry[1]).map(([type]) => ({ type }));
const httpsImage = value => /^https?:\/\//i.test(value || '') ? value.replace(/^http:/i, 'https:') : '';

function lxTrack(source, { id, title, artist, album, duration, cover, hdCover, types, extra }) {
    id = String(id ?? '');
    title = text(title);
    if (!id || !title) return null;
    duration = Math.max(0, Number(duration) || 0);
    const interval = `${Math.floor(duration / 60)}:${String(Math.floor(duration % 60)).padStart(2, '0')}`;
    return {
        id, title, artist: text(artist), album: text(album), duration, artwork: httpsImage(cover),
        data: { lxSource: source, artworkHd: httpsImage(hdCover), lxMusicInfo: {
            source, songmid: id, name: title, singer: text(artist), albumName: text(album), interval, types,
            ...extra
        } }
    };
}

function kugouTrack(row) {
    const types = [['flac24bit', row.ResFileHash], ['flac', row.SQFileHash], ['320k', row.HQFileHash], ['128k', row.FileHash]]
        .filter(([, hash]) => typeof hash === 'string' && hash.length > 0).map(([type, hash]) => ({ type, hash }));
    const hashes = Object.fromEntries(types.map(({ type, hash }) => [type, { hash }]));
    return lxTrack('kg', {
        id: row.Audioid || row.FileHash, title: row.OriSongName || row.SongName,
        artist: singers(row.Singers) || row.SingerName, album: row.AlbumName, duration: row.Duration,
        cover: String(row.Image || '').replace('{size}', '400'), types,
        extra: { hash: row.FileHash, albumId: String(row.AlbumID ?? ''), albumAudioId: row.MixSongID, _types: hashes }
    });
}

function neteaseTrack(row) {
    const album = row.al || row.album || {};
    const artists = row.ar || row.artists || [];
    const types = qualities(['flac24bit', row.hr], ['flac', row.sq], ['320k', row.h || row.hMusic], ['128k', row.l || row.lMusic]);
    return lxTrack('wy', {
        id: row.id, title: row.name, artist: singers(artists), album: album.name,
        duration: Number(row.dt ?? row.duration) / 1000, cover: album.picUrl || artists[0]?.img1v1Url, types,
        extra: { albumId: String(album.id ?? '') }
    });
}

function qqTrack(row) {
    const albumId = row.album?.mid || row.albummid || '';
    const file = row.file || {};
    return lxTrack('tx', {
        id: row.mid || row.songmid, title: row.title || row.songname, artist: singers(row.singer),
        album: row.album?.name || row.albumname, duration: row.interval,
        cover: /^[\w-]+$/.test(albumId) ? `https://y.gtimg.cn/music/photo_new/T002R500x500M000${albumId}.jpg` : '',
        types: qualities(['flac24bit', Number(file.size_hires)], ['flac', Number(file.size_flac || row.sizeflac)],
            ['320k', Number(file.size_320mp3 || row.size320)], ['128k', Number(file.size_128mp3 || row.size128)]),
        extra: { songId: row.id || row.songid, albumId, albumMid: albumId, strMediaMid: file.media_mid || row.media_mid || '',
            albumDate: row.album?.time_public || row.time_public ||
                (Number(row.pubtime) > 0 && row.pubtime < 4102444800 ? new Date(row.pubtime * 1000).toISOString().slice(0, 10) : '') }
    });
}

function miguTrack(row) {
    const album = row.albums?.[0] || {};
    const formats = new Set((row.newRateFormats || row.rateFormats || []).map(format => format.formatType));
    const images = Array.isArray(row.imgItems)
        ? row.imgItems.filter(image => image?.img).sort((a, b) => Number(a.imgSizeType) - Number(b.imgSizeType)) : [];
    return lxTrack('mg', {
        id: row.copyrightId || row.id, title: row.name || row.songName, artist: singers(row.singers),
        album: album.name || row.albumName, duration: row.duration, cover: images[0]?.img, hdCover: images.at(-1)?.img,
        types: qualities(['flac24bit', formats.has('ZQ24')], ['flac', formats.has('SQ')],
            ['320k', formats.has('HQ')], ['128k', formats.has('PQ')]),
        extra: { copyrightId: row.copyrightId, contentId: row.contentId, albumId: album.id,
            lrcUrl: row.lyricUrl || row.lrcUrl, mrcUrl: row.mrcUrl || row.mrcurl, trcUrl: row.trcUrl || row.trcurl }
    });
}

function qishuiCover(image, size) {
    const url = httpsImage(image?.urls?.find(Boolean));
    if (!/^https:\/\/[a-z0-9-]+\.douyinpic\.com\/img\/$/i.test(url)) return url;
    if (!/^tos-[a-z0-9-]+\/[a-z0-9_-]+$/i.test(image.uri || '') ||
        !/^tplv-[a-z0-9]+$/i.test(image.template_prefix || '')) return '';
    return url + image.uri + '~' + image.template_prefix + '-resize:' + size + ':' + size + '.image';
}

async function fetchCatalogue(url, name, headers, timeout = 8000) {
    const { status, body } = await host.request(url, { timeout, headers });
    const data = status === 200 ? parseCatalogue(body) : null;
    if (!data || typeof data !== 'object') throw new Error(`${name}曲库暂不可用，请稍后重试`);
    return data;
}

function results(raw, total, page, size, map) {
    const rows = Array.isArray(raw) ? raw : [];
    return { tracks: rows.slice(0, size).map(map).filter(Boolean), hasMore: page * size < Number(total), totalPages: Math.ceil(Number(total) / size) };
}

const adapters = {
    async kw(q, page, size) {
        const url = 'https://search.kuwo.cn/r.s?client=kt&ft=music&encoding=utf8&rformat=json&ver=mbox&vipver=MUSIC_9.1.1.2'
            + `&all=${q}&pn=${page - 1}&rn=${size}`;
        const catalogue = await fetchCatalogue(url, '酷我');
        return results(catalogue.abslist, catalogue.TOTAL, page, size, kuwoTrack);
    },
    async kg(q, page, size) {
        const url = 'https://songsearch.kugou.com/song_search_v2?platform=AndroidFilter&iscorrection=1'
            + `&keyword=${q}&pagesize=${size}&page=${page}`;
        const catalogue = await fetchCatalogue(url, '酷狗');
        if (catalogue.error_code !== 0) throw new Error('酷狗曲库暂不可用');
        return results(catalogue.data?.lists, catalogue.data?.total, page, size, kugouTrack);
    },
    async wy(q, page, size) {
        const url = `https://music.163.com/api/search/get/web?s=${q}&type=1&limit=${size}&offset=${(page - 1) * size}`;
        const catalogue = await fetchCatalogue(url, '网易云', { Referer: 'https://music.163.com/' });
        if (catalogue.code !== 200) throw new Error('网易云曲库暂不可用');
        return results(catalogue.result?.songs, catalogue.result?.songCount, page, size, neteaseTrack);
    },
    async tx(q, page, size) {
        const url = 'https://i.y.qq.com/s.music/fcgi-bin/search_for_qq_cp?ct=24&qqmusic_ver=1298&new_json=1'
            + `&remoteplace=txt.yqq.song&w=${q}&p=${page}&n=${size}&format=json`;
        const catalogue = await fetchCatalogue(url, 'QQ 音乐', { Referer: 'https://y.qq.com/', Origin: 'https://y.qq.com' });
        if (!catalogue.data?.song) throw new Error('QQ 音乐曲库暂不可用');
        return results(catalogue.data.song.list, catalogue.data.song.totalnum, page, size, qqTrack);
    },
    async mg(q, page) {
        const size = 20;
        const path = '/MIGUM2.0/v1.0/content/search_all.do?searchSwitch=%7B%22song%22%3A1%7D'
            + `&pageNo=${page}&pageSize=${size}&text=${q}`;
        for (const domain of ['app.c.nf.migu.cn', 'pd.musicapp.migu.cn']) {
            try {
                const catalogue = await fetchCatalogue(`https://${domain}${path}`, '咪咕', undefined, 4500);
                if (catalogue.code === '000000') {
                    return results(catalogue.songResultData?.result, catalogue.songResultData?.totalCount, page, size, miguTrack);
                }
            } catch { /* Try the other public Migu endpoint. */ }
        }
        throw new Error('咪咕曲库暂不可用，请稍后重试');
    },
    async qs(q) {
        const input = decodeURIComponent(q).trim();
        const id = /^\d{15,22}$/.exec(input)?.[0]
            || /https:\/\/music\.douyin\.com\/qishui\/share\/track\?[^\s#]*\btrack_id=(\d{15,22})(?!\d)/i.exec(input)?.[1];
        if (!id) throw new Error('汽水音乐请粘贴官方歌曲分享链接，或输入曲目 ID');
        const catalogue = await fetchCatalogue(`https://beta-luna.douyin.com/luna/h5/seo_track?track_id=${id}&device_platform=web`, '汽水');
        const row = catalogue.seo_track?.track;
        if (!row?.name) return { tracks: [], hasMore: false };
        const cover = row.url_cover || row.album?.url_cover;
        const song = lxTrack('qs', {
            id, title: row.name, artist: singers(row.artists), album: row.album?.name, duration: Number(row.duration) / 1000,
            cover: qishuiCover(cover, 200), hdCover: qishuiCover(cover, 960), types: [{ type: '128k' }]
        });
        return { tracks: [song], hasMore: false };
    }
};


// Platform chart IDs and schemas follow LX musicSdk/*/leaderboard.js.
// These are real ranked feeds. Never replace an unavailable board with a keyword search.
const chartLists = {
    kw: [['16', '热歌榜'], ['17', '新歌榜'], ['93', '飙升榜'], ['158', '抖音热歌榜']],
    kg: [['8888', 'TOP500'], ['74534', '新歌榜'], ['6666', '飙升榜'], ['52144', '短视频热歌榜']],
    wy: [['3778678', '热歌榜'], ['3779629', '新歌榜'], ['19723756', '飙升榜'], ['2884035', '原创榜']],
    tx: [['26', '热歌榜'], ['27', '新歌榜'], ['4', '流行指数榜'], ['62', '飙升榜']],
    mg: [['27186466', '尖叫热歌榜'], ['27553319', '尖叫新歌榜'], ['27553408', '尖叫原创榜']]
};

function chartPage(rows, page, size, map, title) {
    const list = Array.isArray(rows) ? rows : [];
    const offset = (page - 1) * size;
    return { ...results(list.slice(offset), list.length, page, size, map), title };
}

function kugouChartTrack(row) {
    return kugouTrack({
        Audioid: row.audio_id, FileHash: row.hash, OriSongName: row.songname,
        Singers: row.authors?.map(author => ({ name: author.author_name })),
        SingerName: row.h5_author_name, AlbumName: row.remark, Duration: row.duration,
        Image: row.album_sizable_cover || row.trans_param?.union_cover,
        AlbumID: row.album_id, MixSongID: row.album_audio_id,
        ResFileHash: row.hash_high, SQFileHash: row.sqhash, HQFileHash: row['320hash']
    });
}

function miguChartTrack(row) {
    const parts = String(row.length || '').split(':');
    const duration = parts.reduce((seconds, part) => seconds * 60 + (Number(part) || 0), 0);
    const track = miguTrack({ ...row, singers: row.artists, albums: [{ id: row.albumId, name: row.album }],
        duration, imgItems: row.albumImgs, lyricUrl: row.lrcUrl,
        newRateFormats: (row.newRateFormats || row.rateFormats || [])
            .map(format => ({ ...format, formatType: format.formatType === 'ZQ' ? 'ZQ24' : format.formatType })) });
    if (track) track.data.lxMusicInfo.songmid = String(row.songId);
    return track;
}

const chartAdapters = {
    async kw(id, page, size) {
        const data = await fetchCatalogue('https://kbangserver.kuwo.cn/ksong.s?from=pc&fmt=json&type=bang&data=content'
            + '&id=' + id + '&pn=' + (page - 1) + '&rn=' + size + '&show_copyright_off=0&pcmp4=1&isbang=1', '酷我');
        if (!Array.isArray(data.musiclist)) throw new Error('酷我榜单暂不可用');
        const result = results(data.musiclist, data.num, page, size, row => kuwoTrack({
            MUSICRID: 'MUSIC_' + row.id, SONGNAME: row.name, ARTIST: row.artist, ALBUM: row.album,
            ALBUMID: row.albumid, DURATION: row.song_duration, FORMATS: row.formats, N_MINFO: row.n_minfo
        }));
        // The ranked feed omits covers. Resolve them by track ID with LX's native picture endpoint.
        // Bound concurrency; a missing cover must not discard the ranking or its playback metadata.
        let next = 0;
        await Promise.all(Array.from({ length: 5 }, async () => {
            while (next < result.tracks.length) {
                const track = result.tracks[next++];
                try {
                    const response = await host.request('https://artistpicserver.kuwo.cn/pic.web?corp=kuwo&type=rid_pic&pictype=500&size=500&rid=' + track.id, { timeout: 1000 });
                    if (response.status === 200 && typeof response.body === 'string') {
                        // The legacy picture service returns an HTTP-only CDN alias. Use the same
                        // HTTPS artwork origin as the catalogue, then let the shared HD loader size it.
                        track.artwork = httpsImage(response.body.trim())
                            .replace(/^https:\/\/img\d+\.kwcdn\.kuwo\.cn\/star\//i, 'https://img4.kuwo.cn/star/');
                    }
                } catch { /* The board remains usable when the artwork service is unavailable. */ }
            }
        }));
        return { ...result, title: data.name };
    },
    async kg(id, page, size) {
        // HTTPS mobile feed uses the same ranked song schema as LX's mobile CDN endpoint.
        const data = await fetchCatalogue('https://m.kugou.com/rank/info/?rankid=' + id + '&page=' + page + '&json=true', '酷狗');
        if (!Array.isArray(data.songs?.list)) throw new Error('酷狗榜单暂不可用');
        return { ...results(data.songs.list, data.songs.total, page, Number(data.songs.pagesize) || size, kugouChartTrack),
            title: data.info?.rankname };
    },
    async wy(id, page, size) {
        const data = await fetchCatalogue('https://music.163.com/api/playlist/detail?id=' + id + '&n=1000', '网易云', { Referer: 'https://music.163.com/' });
        const board = data.playlist || data.result;
        if (data.code !== 200 || !Array.isArray(board?.tracks)) throw new Error('网易云榜单暂不可用');
        return chartPage(board.tracks, page, size, neteaseTrack, board.name);
    },
    async tx(id, page, size) {
        const request = { toplist: { module: 'musicToplist.ToplistInfoServer', method: 'GetDetail',
            param: { topid: Number(id), num: 300 } }, comm: { uin: 0, format: 'json', ct: 20, cv: 1859 } };
        const data = await fetchCatalogue('https://u.y.qq.com/cgi-bin/musicu.fcg?data=' + encodeURIComponent(JSON.stringify(request)), 'QQ 音乐', { Referer: 'https://y.qq.com/' });
        const board = data.toplist?.data;
        if (data.toplist?.code !== 0 || !Array.isArray(board?.songInfoList)) throw new Error('QQ 音乐榜单暂不可用');
        return chartPage(board.songInfoList, page, size, qqTrack, board.data?.title);
    },
    async mg(id, page, size) {
        const data = await fetchCatalogue('https://app.c.nf.migu.cn/MIGUM2.0/v1.0/content/querycontentbyId.do?columnId=' + id + '&needAll=0', '咪咕');
        const board = data.columnInfo;
        if (data.code !== '000000' || !Array.isArray(board?.contents)) throw new Error('咪咕榜单暂不可用');
        return chartPage(board.contents.filter(item => item.objectInfo?.songId).map(item => item.objectInfo), page, size, miguChartTrack, board.columnTitle);
    }
};

// Only the album identifier comes from search. Get every track from the album itself.
async function qqAlbumPage(mid, begin) {
    if (!/^[a-zA-Z0-9]{1,40}$/.test(mid)) throw new Error('专辑编号无效');
    const request = { comm: { ct: 24, cv: 0, format: 'json' }, req_0: {
        module: 'music.musichallAlbum.AlbumSongList', method: 'GetAlbumSongList',
        param: { albumMid: mid, begin, num: 60, order: 2 }
    }};
    const data = await fetchCatalogue('https://u.y.qq.com/cgi-bin/musicu.fcg?data=' +
        encodeURIComponent(JSON.stringify(request)), 'QQ 音乐', { Referer: 'https://y.qq.com/' });
    const album = data.req_0?.data;
    if (data.req_0?.code !== 0 || album?.albumMid !== mid || !Array.isArray(album.songList))
        throw new Error('QQ 音乐暂时无法提供这张专辑');
    const tracks = album.songList.map(item => {
        const song = item.songInfo || item.track;
        if (!song) return null;
        const track = qqTrack(song);
        if (track) {
            track.data.albumDisc = Number(song.index_cd) || 0;
            track.data.albumIndex = Number(song.index_album) || 0;
        }
        return track;
    });
    return { total: album.totalNum, tracks };
}

module.exports = {
    getAlbum: qqAlbumPage,
    getCharts(platform) { return (chartLists[platform] || []).map(([id, name]) => ({ id, name })); },
    async getChart(id, page, platform) {
        if (!chartLists[platform]?.some(([key]) => key === id)) throw new Error('该平台没有此排行榜');
        return chartAdapters[platform](id, Math.max(1, Number(page) || 1), 30);
    },
    async search(query, page, platform) {
        if (!Object.hasOwn(adapters, platform)) throw new Error('该平台缺少可用的搜索接口');
        return adapters[platform](encodeURIComponent(query), page, 30);
    }
};
