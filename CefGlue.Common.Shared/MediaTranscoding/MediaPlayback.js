// Runs in each frame before page scripts. Only proxy media that needs codec support.
(function installMediaPlayback({ token, audio, video, frames, path }) {
  if (typeof window === 'undefined' || window.__cefMediaTranscodeHookInstalled) return;
  window.__cefMediaTranscodeHookInstalled = true;

  const supports = type => {
    try { return !!window.MediaSource?.isTypeSupported(type); }
    catch { return false; }
  };
  const nativeAac = supports('audio/mp4; codecs="mp4a.40.2"');
  const needsHlsAudio = audio && !nativeAac;
  const needsDirectAudio = audio && !document.createElement('audio').canPlayType('audio/aac');
  const needsVideo = video && !(nativeAac && supports('video/mp4; codecs="avc1.4d401f"'));
  const httpPage = /^https?:$/.test(location.protocol);
  const endpoint = (httpPage ? location.origin : 'https://cefglue-media.localhost') + path;

  function sourceUrl(value) {
    if (!value || typeof value !== 'string') return null;
    try {
      const url = new URL(value, document.baseURI);
      return /^https?:$/.test(url.protocol) && url.pathname !== path ? url : null;
    } catch { return null; }
  }

  function proxyUrl(url, kind) {
    if (!url || (kind === 'video' && !/\.m3u8?$/i.test(url.pathname))) return null;
    const query = new URLSearchParams({ token, media: kind, url: url.href });
    if (httpPage) query.set('referer', location.origin + location.pathname);
    return endpoint + '?' + query;
  }

  function hlsKind(media) {
    if (needsHlsAudio && media?.tagName === 'AUDIO') return 'audio';
    if (needsVideo && media?.tagName === 'VIDEO') return 'video';
    return null;
  }

  function emit(hls, name, data) {
    if (typeof hls.trigger === 'function') hls.trigger(name, data);
    else hls.emit?.(name, name, data);
  }

  // Media Foundation produces NV12 and s16. Read one packet at a time and pace
  // both tracks against the same clock so fetch backpressure reaches the decoder.
  async function pumpFrames(reader, video, audio, signal, current) {
    const header = new DataView(new ArrayBuffer(20));
    let chunk, picture, samples, start;
    async function fill(target) {
      let pos = 0;
      while (pos < target.length) {
        if (!chunk?.length) {
          const { done, value } = await reader.read();
          if (done) {
            if (pos) throw new Error('Truncated media packet');
            return false;
          }
          chunk = value;
        }
        const count = Math.min(chunk.length, target.length - pos);
        target.set(chunk.subarray(0, count), pos);
        chunk = chunk.subarray(count);
        pos += count;
      }
      return true;
    }

    const writers = [];
    try {
      writers.push(video.writable.getWriter(), audio.writable.getWriter());
      const bytes = new Uint8Array(header.buffer);
      while (current() && await fill(bytes)) {
        const length = header.getUint32(0, true);
        const width = header.getUint16(4, true), height = header.getUint16(6, true);
        const sampleRate = header.getUint32(8, true);
        const timestamp = Number(header.getBigInt64(12, true));
        if (!length || !height || !Number.isSafeInteger(timestamp) || timestamp < 0 ||
            (width ? width > 4096 || height > 2160 || length !== width * height * 1.5 :
             length > 262144 || height > 8 || length % (2 * height) || sampleRate < 8000 || sampleRate > 192000))
          throw new Error('Invalid media packet');
        if (width && picture?.length !== length) picture = new Uint8Array(length);
        if (!width && !(samples?.length >= length)) samples = new Uint8Array(length);
        const data = width ? picture : samples.subarray(0, length);
        if (!await fill(data)) throw new Error('Missing media data');
        const lead = 60;
        const now = performance.now();
        start ??= now - lead;
        const delay = start + timestamp / 1000 - now;
        if (delay > 5000) throw new Error('Discontinuous media clock');
        if (delay < -150 - lead) start -= delay + lead;
        if (delay > 1) await new Promise(resolve => {
          const timer = setTimeout(finish, delay);
          function finish() {
            clearTimeout(timer);
            signal.removeEventListener('abort', finish);
            resolve();
          }
          signal.addEventListener('abort', finish, { once: true });
        });
        if (signal.aborted || !current()) break;
        const frame = width ?
          new VideoFrame(data, { format: 'NV12', codedWidth: width, codedHeight: height, timestamp }) :
          new AudioData({ format: 's16', numberOfChannels: height, numberOfFrames: length / (2 * height),
                          sampleRate, timestamp, data });
        try { await writers[width ? 0 : 1].write(frame); }
        finally { frame.close(); }
      }
    } finally {
      for (const writer of writers) writer.releaseLock();
      reader.releaseLock();
    }
  }

  // A binding owns its listeners, request and any generated tracks. A late destroy
  // must not clear a replacement player's source on the same element.
  const owners = new WeakMap();
  function bind(media, src, Hls, hls) {
    owners.get(media)?.();
    const controller = new AbortController();
    const { signal } = controller;
    const preload = media.getAttribute('preload');
    let initial = media.getAttribute('src');
    const direct = !hls;
    const connected = media.isConnected;
    let stream, element = false, retryFrames = false, loaded = false;
    const owned = () => owners.get(media) === release;
    const current = () => owned() && (element ? media.src === src :
      (!connected || media.isConnected) && media.getAttribute('src') === initial && media.srcObject === (stream ?? null));
    owners.set(media, release);

    function fail() {
      if (!current()) return;
      if (direct) media.dispatchEvent(new Event('error'));
      else emit(hls, Hls.Events?.ERROR ?? 'hlsError', {
        type: Hls.ErrorTypes?.NETWORK_ERROR ?? 'networkError',
        details: Hls.ErrorDetails?.MANIFEST_LOAD_ERROR ?? 'manifestLoadError',
        fatal: true
      });
    }

    function playElement() {
      element = true;
      media.src = src;
      if (direct) media.play().catch(() => {});
    }

    async function playFrames(negotiate) {
      const tracks = [];
      let response;
      try {
        response = await fetch(src + '&transport=' + (negotiate ? 'auto' : 'frames'), { signal });
        if (!current()) return;
        if (response.status === 204) {
          retryFrames = response.headers.get('X-CefGlue-Retry-Frames') === '1';
          playElement();
          return;
        }
        if (!response.ok || response.headers.get('Content-Type')?.split(';')[0] !== 'application/x-cefglue-frames') {
          throw new Error('No decoded tracks');
        }
        for (const kind of ['video', 'audio']) tracks.push(new MediaStreamTrackGenerator({ kind }));
        stream = new MediaStream(tracks);
        media.srcObject = stream;
        if (direct || !media.paused) media.play().catch(() => {});
        await pumpFrames(response.body.getReader(), tracks[0], tracks[1], signal, current);
      } catch {
        if (signal.aborted || !owned()) return;
        if (negotiate && !loaded && current()) {
          if (stream) media.srcObject = null;
          playElement();
        } else fail();
      } finally {
        for (const track of tracks) track.stop();
        if (response?.body && !response.body.locked) await response.body.cancel().catch(() => {});
        if (owned() && !current()) release();
      }
    }

    media.addEventListener('error', event => {
      if (!current() || !element) return;
      if (retryFrames && !loaded) {
        event.stopImmediatePropagation();
        retryFrames = element = false;
        media.removeAttribute('src');
        initial = null;
        playFrames(false);
      } else if (!direct) fail();
    }, { signal });
    media.addEventListener('loadedmetadata', () => {
      if (!current()) return;
      loaded = true;
      if (!direct) emit(hls, Hls.Events?.MANIFEST_PARSED ?? 'hlsManifestParsed', {
        levels: [], audioTracks: [], subtitleTracks: [], firstLevel: 0, stats: {}
      });
    }, { once: true, signal });
    media.addEventListener('emptied', () => {
      if (owned() && !current()) release();
    }, { signal });
    media.preload = 'auto';
    const canFrames = media.tagName === 'VIDEO' && window.MediaStreamTrackGenerator && window.VideoFrame && window.AudioData;
    if (frames === 1 && canFrames) playFrames(true);
    else {
      retryFrames = frames === 2 && canFrames;
      playElement();
    }

    function release() {
      const clear = current();
      controller.abort();
      stream?.getTracks().forEach(track => track.stop());
      if (!owned()) return;
      owners.delete(media);
      if (stream && media.srcObject === stream) media.srcObject = null;
      if (!clear) return;
      media.pause();
      media.removeAttribute('src');
      if (preload === null) media.removeAttribute('preload');
      else media.setAttribute('preload', preload);
      media.load();
    }
    return release;
  }

  const wrapped = new WeakSet();
  function wrap(Hls) {
    const proto = Hls?.prototype;
    if (!proto || wrapped.has(proto)) return;
    const { loadSource, attachMedia, detachMedia, destroy } = proto;
    if (![loadSource, attachMedia, detachMedia, destroy].every(fn => typeof fn === 'function')) return;
    const sessions = new WeakMap();

    // loadSource and attachMedia may arrive in either order. Delay the first
    // call until we know both the URL and the element type.
    function connect(hls, state) {
      const { media, url } = state;
      const kind = hlsKind(media);
      const src = kind && proxyUrl(sourceUrl(url), kind);
      state.release?.();
      if (src) {
        state.release = bind(media, src, Hls, hls);
      } else {
        sessions.set(hls, { native: true });
        attachMedia.call(hls, media);
        return loadSource.call(hls, url);
      }
    }

    proto.loadSource = function(url) {
      const state = sessions.get(this) ?? {};
      if (state.native) return loadSource.apply(this, arguments);
      if (!state.media && !sourceUrl(url)) {
        sessions.set(this, { native: true });
        return loadSource.apply(this, arguments);
      }
      state.url = url;
      sessions.set(this, state);
      if (state.media) return connect(this, state);
    };

    proto.attachMedia = function(media) {
      const state = sessions.get(this) ?? {};
      if (state.native || (!state.url && !hlsKind(media))) {
        sessions.set(this, { native: true });
        return attachMedia.apply(this, arguments);
      }
      state.media = media;
      sessions.set(this, state);
      if (state.url) return connect(this, state);
    };

    if (detachMedia) proto.detachMedia = function() {
      const state = sessions.get(this);
      sessions.delete(this);
      if (!state || state.native) return detachMedia.apply(this, arguments);
      state.release?.();
    };
    if (destroy) proto.destroy = function() {
      const state = sessions.get(this);
      state?.release?.();
      try { return destroy.apply(this, arguments); }
      finally { sessions.delete(this); }
    };
    wrapped.add(proto);
  }

  if (needsHlsAudio || needsVideo) {
    try {
      let Hls = window.Hls;
      wrap(Hls);
      Object.defineProperty(window, 'Hls', {
        configurable: true, enumerable: true,
        get() { wrap(Hls); return Hls; },
        set(value) { Hls = value; wrap(value); }
      });
    } catch { /* A page may own a non-configurable Hls global. */ }
  }

  if (needsDirectAudio || needsVideo) {
    window.addEventListener('error', event => {
      const media = event.target;
      const kind = media?.tagName === 'AUDIO' && needsDirectAudio ? 'audio' :
                   media?.tagName === 'VIDEO' && needsVideo ? 'video' : null;
      if (!event.isTrusted || !kind || ![3, 4].includes(media.error?.code)) return;
      const src = proxyUrl(sourceUrl(media.currentSrc || media.getAttribute('src')), kind);
      if (!src) return;
      event.stopImmediatePropagation();
      bind(media, src);
    }, true);
  }
})
