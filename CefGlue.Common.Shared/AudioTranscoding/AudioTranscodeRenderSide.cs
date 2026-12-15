#nullable enable
using System.Collections.Concurrent;
using System.Text.Json;

namespace Xilium.CefGlue.Common.Shared.AudioTranscoding
{
    /// <summary>
    /// Renderer-side entry point and JavaScript hook builder for transparent audio-only transcoding.
    /// Keeps upstream <c>RenderProcessHandler</c> integration down to two single-line calls.
    /// </summary>
    internal static class AudioTranscodeRenderSide
    {
        public const string TokenExtraInfoKey = "AudioTranscodeToken";
        private const int MaxTrackedBrowsers = 256;

        private static readonly ConcurrentDictionary<int, string> BrowserTokens = new();
        private static readonly ConcurrentQueue<int> BrowserOrder = new();

        public static void OnBrowserCreated(CefBrowser? browser, CefDictionaryValue? extraInfo)
        {
            var token = extraInfo?.GetString(TokenExtraInfoKey);
            if (browser == null || string.IsNullOrEmpty(token))
            {
                return;
            }

            if (BrowserTokens.TryAdd(browser.Identifier, token))
            {
                BrowserOrder.Enqueue(browser.Identifier);
                while (BrowserTokens.Count > MaxTrackedBrowsers && BrowserOrder.TryDequeue(out var oldest))
                {
                    BrowserTokens.TryRemove(oldest, out _);
                }
            }
            else
            {
                BrowserTokens[browser.Identifier] = token;
            }
        }

        public static void OnContextCreated(CefBrowser? browser, CefV8Context? context)
        {
            if (browser == null || context == null || !BrowserTokens.TryGetValue(browser.Identifier, out var token))
            {
                return;
            }

            if (!context.Enter())
            {
                return;
            }

            try
            {
                var script = BuildHookScript(token);
                context.TryEval(script, "cefglue://audio-transcode-hook.js", 1, out _, out _);
            }
            finally
            {
                context.Exit();
            }
        }

        public static string BuildHookScript(string token)
        {
            var encodedToken = JsonSerializer.Serialize(token);

            return $$"""
(function() {
  if (typeof window === 'undefined' || window.__cefAudioTranscodeHookInstalled) {
    return;
  }
  window.__cefAudioTranscodeHookInstalled = true;

  var PROXY_TOKEN = {{encodedToken}};
  var SAME_ORIGIN_PATH = '/__cefglue_audio_stream';
  var VIRTUAL_HOST_BASE_URL = 'https://cefglue-audio.localhost' + SAME_ORIGIN_PATH;

  function getStreamEndpointBase() {
    try {
      if (window.location && /^https?:$/i.test(window.location.protocol) && window.location.origin && window.location.origin !== 'null') {
        return window.location.origin + SAME_ORIGIN_PATH;
      }
    } catch (e) {}
    return VIRTUAL_HOST_BASE_URL;
  }

  function isProxiedUrl(u) {
    if (typeof u !== 'string' || !u) return false;
    return u.indexOf(VIRTUAL_HOST_BASE_URL) === 0 || u.indexOf(SAME_ORIGIN_PATH + '?') >= 0;
  }

  var hasNativeAacMse = false;
  try {
    hasNativeAacMse =
      typeof window.MediaSource !== 'undefined' &&
      typeof window.MediaSource.isTypeSupported === 'function' &&
      window.MediaSource.isTypeSupported('audio/mp4; codecs="mp4a.40.2"');
  } catch (e) {}

  var hasNativeAacAudio = false;
  try {
    if (typeof document !== 'undefined' && typeof document.createElement === 'function') {
      var probe = document.createElement('audio');
      hasNativeAacAudio = !!(probe && typeof probe.canPlayType === 'function' && probe.canPlayType('audio/aac') !== '');
    }
  } catch (e) {}

  if (hasNativeAacMse && hasNativeAacAudio) {
    return;
  }

  function isAudioElement(el) {
    return !!(el && el.tagName === 'AUDIO');
  }

  function buildProxyUrl(rawUrl) {
    if (typeof rawUrl !== 'string' || !rawUrl || isProxiedUrl(rawUrl)) {
      return null;
    }
    var resolved;
    try {
      resolved = new URL(rawUrl, window.location ? window.location.href : undefined).href;
    } catch (e) {
      return null;
    }
    if (!/^https?:\/\//i.test(resolved)) {
      return null;
    }
    var ref = '';
    try {
      if (window.location && /^https?:\/\//i.test(window.location.href)) {
        ref = '&referer=' + encodeURIComponent(window.location.href);
      }
    } catch (e) {}
    return getStreamEndpointBase() + '?token=' + encodeURIComponent(PROXY_TOKEN) + '&url=' + encodeURIComponent(resolved) + ref;
  }

  function emitHlsEvent(instance, eventName, data) {
    try {
      if (typeof instance.trigger === 'function') {
        instance.trigger(eventName, data);
      } else if (typeof instance.emit === 'function') {
        instance.emit(eventName, eventName, data);
      }
    } catch (e) {}
  }

  function cleanupProxiedHls(instance) {
    instance.__cefDestroyed = true;
    var media = instance.__cefMedia;
    if (media && instance.__cefOnMediaError) {
      try { media.removeEventListener('error', instance.__cefOnMediaError); } catch (e) {}
      instance.__cefOnMediaError = null;
    }
    if (media && instance.__cefProxied) {
      try {
        var currentSrc = media.getAttribute('src') || media.src || '';
        if (isProxiedUrl(currentSrc)) {
          media.pause();
          media.removeAttribute('src');
          media.load();
        }
      } catch (e) {}
    }
    instance.__cefProxied = false;
    instance.__cefPendingUrl = null;
  }

  function wrapHlsConstructor(HlsCtor) {
    if (!HlsCtor || !HlsCtor.prototype) {
      return;
    }

    var proto = HlsCtor.prototype;

    function activateProxy(instance, media, rawUrl) {
      var proxyUrl = buildProxyUrl(rawUrl);
      if (!proxyUrl) {
        if (proto.__cefOrigAttachMedia) proto.__cefOrigAttachMedia.call(instance, media);
        if (proto.__cefOrigLoadSource) proto.__cefOrigLoadSource.call(instance, rawUrl);
        return;
      }

      instance.__cefProxied = true;
      instance.__cefDestroyed = false;
      instance.__cefMedia = media;

      if (instance.__cefOnMediaError) {
        try { media.removeEventListener('error', instance.__cefOnMediaError); } catch (e) {}
      }

      var onMediaError = function() {
        if (instance.__cefDestroyed) return;
        var errorEvent = (HlsCtor.Events && HlsCtor.Events.ERROR) || 'hlsError';
        var networkType = (HlsCtor.ErrorTypes && HlsCtor.ErrorTypes.NETWORK_ERROR) || 'networkError';
        var details = (HlsCtor.ErrorDetails && HlsCtor.ErrorDetails.MANIFEST_LOAD_ERROR) || 'manifestLoadError';
        emitHlsEvent(instance, errorEvent, { type: networkType, details: details, fatal: true });
      };
      instance.__cefOnMediaError = onMediaError;
      media.addEventListener('error', onMediaError, { once: true });

      media.src = proxyUrl;

      var manifestEvent = (HlsCtor.Events && HlsCtor.Events.MANIFEST_PARSED) || 'hlsManifestParsed';
      Promise.resolve().then(function() {
        if (instance.__cefDestroyed) return;
        emitHlsEvent(instance, manifestEvent, {
          levels: [],
          audioTracks: [],
          subtitleTracks: [],
          firstLevel: 0,
          stats: {}
        });
      });
    }

    if (typeof proto.loadSource === 'function' && !proto.loadSource.__cefAudioWrapped) {
      var origLoadSource = proto.loadSource;
      proto.__cefOrigLoadSource = origLoadSource;
      var wrappedLoadSource = function(url) {
        if (hasNativeAacMse || typeof url !== 'string') {
          return origLoadSource.call(this, url);
        }
        if (this.__cefMedia) {
          if (isAudioElement(this.__cefMedia)) {
            activateProxy(this, this.__cefMedia, url);
            return;
          }
          return origLoadSource.call(this, url);
        }
        if (buildProxyUrl(url)) {
          this.__cefPendingUrl = url;
          return;
        }
        return origLoadSource.call(this, url);
      };
      wrappedLoadSource.__cefAudioWrapped = true;
      proto.loadSource = wrappedLoadSource;
    }

    if (typeof proto.attachMedia === 'function' && !proto.attachMedia.__cefAudioWrapped) {
      var origAttachMedia = proto.attachMedia;
      proto.__cefOrigAttachMedia = origAttachMedia;
      var wrappedAttachMedia = function(media) {
        if (hasNativeAacMse || !media) {
          return origAttachMedia.call(this, media);
        }
        this.__cefMedia = media;
        if (this.__cefPendingUrl) {
          var pendingUrl = this.__cefPendingUrl;
          this.__cefPendingUrl = null;
          if (isAudioElement(media)) {
            activateProxy(this, media, pendingUrl);
            return;
          }
          origAttachMedia.call(this, media);
          if (typeof proto.__cefOrigLoadSource === 'function') {
            proto.__cefOrigLoadSource.call(this, pendingUrl);
          }
          return;
        }
        if (isAudioElement(media)) {
          return;
        }
        return origAttachMedia.call(this, media);
      };
      wrappedAttachMedia.__cefAudioWrapped = true;
      proto.attachMedia = wrappedAttachMedia;
    }

    if (typeof proto.detachMedia === 'function' && !proto.detachMedia.__cefAudioWrapped) {
      var origDetachMedia = proto.detachMedia;
      var wrappedDetachMedia = function() {
        if (this.__cefProxied) {
          cleanupProxiedHls(this);
          return;
        }
        return origDetachMedia.call(this);
      };
      wrappedDetachMedia.__cefAudioWrapped = true;
      proto.detachMedia = wrappedDetachMedia;
    }

    if (typeof proto.destroy === 'function' && !proto.destroy.__cefAudioWrapped) {
      var origDestroy = proto.destroy;
      var wrappedDestroy = function() {
        if (this.__cefProxied || this.__cefPendingUrl) {
          cleanupProxiedHls(this);
        }
        return origDestroy.call(this);
      };
      wrappedDestroy.__cefAudioWrapped = true;
      proto.destroy = wrappedDestroy;
    }
  }

  if (!hasNativeAacMse) {
    try {
      var currentHls = window.Hls;
      if (currentHls) {
        wrapHlsConstructor(currentHls);
      }
      Object.defineProperty(window, 'Hls', {
        configurable: true,
        enumerable: true,
        get: function() {
          if (currentHls) {
            wrapHlsConstructor(currentHls);
          }
          return currentHls;
        },
        set: function(value) {
          currentHls = value;
          wrapHlsConstructor(value);
        }
      });
    } catch (e) {}
  }

  if (!hasNativeAacAudio) {
    window.addEventListener('error', function(event) {
      var target = event && event.target;
      if (!isAudioElement(target)) {
        return;
      }
      var mediaError = target.error;
      if (!mediaError || (mediaError.code !== 3 && mediaError.code !== 4)) {
        return;
      }
      var origSrc = target.currentSrc || target.getAttribute('src') || '';
      if (!origSrc || (target.dataset && target.dataset.cefAudioProxied === origSrc)) {
        return;
      }
      var proxyUrl = buildProxyUrl(origSrc);
      if (!proxyUrl) {
        return;
      }
      if (target.dataset) {
        target.dataset.cefAudioProxied = origSrc;
      }
      try { event.stopImmediatePropagation(); } catch (e) {}
      target.src = proxyUrl;
      try {
        var playPromise = target.play();
        if (playPromise && typeof playPromise.catch === 'function') {
          playPromise.catch(function() {});
        }
      } catch (e) {}
    }, true);
  }
})();
""";
        }
    }
}
