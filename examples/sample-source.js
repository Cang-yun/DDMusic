// Import this file under Settings → Manage JS sources.
const tracks = [{ id: "soundhelix-1", title: "SoundHelix Song 1", artist: "SoundHelix" }];

module.exports = {
  id: "soundhelix-demo",
  name: "SoundHelix 示例",
  version: "1.0.0",
  apiVersion: 1,
  qualities: [{ id: "mp3", name: "MP3" }],

  async search(query, page) {
    const keyword = query.trim().toLowerCase();
    return { tracks: page === 1 ? tracks.filter(track => track.title.toLowerCase().includes(keyword)) : [], hasMore: false };
  },

  async getPlaylist(id, page) {
    return { title: "SoundHelix 示例", tracks: id === "demo" && page === 1 ? tracks : [], hasMore: false };
  },

  async getMediaSource(track) {
    if (track.id !== tracks[0].id) return null;
    return { url: "https://www.soundhelix.com/examples/mp3/SoundHelix-Song-1.mp3", quality: "mp3" };
  },

  async getLyric() {
    return null;
  }
};
