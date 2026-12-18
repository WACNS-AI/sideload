/* IPAHub public API client (docs/api-contract.md): JSON over fetch, RFC 9457 problem details as ApiError,
   per-request timeout, caller AbortSignal support, and one automatic retry after a short Retry-After on 429 (GET only).
   get(path, params, signal, { fresh: true }) bypasses the browser's HTTP cache (fetch cache mode "no-cache": the
   response is revalidated with the server), for refreshes the user asked for. */
(function (window) {
  'use strict';

  var BASE = '/api/v1';
  var TIMEOUT_MS = 20000;
  var MAX_AUTO_RETRY_SECONDS = 10;

  function ApiError(status, title, detail, retryAfter, errors) {
    var e = new Error(detail || title);
    e.name = 'ApiError';
    e.status = status;
    e.title = title;
    e.detail = detail || '';
    e.retryAfter = retryAfter;
    e.errors = errors || null;
    Object.setPrototypeOf(e, ApiError.prototype);
    return e;
  }
  ApiError.prototype = Object.create(Error.prototype);
  ApiError.prototype.constructor = ApiError;

  var DEFAULT_TITLES = {
    0: 'Network error',
    400: 'Invalid request',
    401: 'Sign-in required',
    403: 'Not allowed',
    404: 'Not found',
    409: 'Conflict',
    429: 'Too many requests',
    500: 'Server error',
    503: 'Temporarily unavailable'
  };

  function defaultTitle(status) {
    return DEFAULT_TITLES[status] || (status >= 500 ? 'Server error' : 'Request failed');
  }

  /** Seconds from a Retry-After header (delta-seconds or HTTP date); null when absent or unparsable. */
  function parseRetryAfter(value) {
    if (!value) return null;
    var trimmed = String(value).trim();
    if (/^\d+$/.test(trimmed)) return parseInt(trimmed, 10);
    var when = Date.parse(trimmed);
    if (isNaN(when)) return null;
    return Math.max(0, Math.ceil((when - Date.now()) / 1000));
  }

  function buildUrl(path, params) {
    var full = path.indexOf('/api/') === 0 ? path : BASE + path;
    var url = new URL(full, window.location.origin);
    if (params) {
      Object.keys(params).forEach(function (key) {
        var v = params[key];
        if (v === undefined || v === null || v === '' || v === false) return;
        if (Array.isArray(v)) {
          if (v.length) url.searchParams.set(key, v.join(','));
          return;
        }
        url.searchParams.set(key, String(v));
      });
    }
    return url.pathname + url.search;
  }

  function isAbort(err) {
    return !!err && err.name === 'AbortError';
  }

  function wait(seconds, signal) {
    return new Promise(function (resolve, reject) {
      var timer = setTimeout(resolve, seconds * 1000);
      if (signal) {
        signal.addEventListener('abort', function () {
          clearTimeout(timer);
          reject(new DOMException('Aborted', 'AbortError'));
        }, { once: true });
      }
    });
  }

  function readProblem(res) {
    var type = res.headers.get('Content-Type') || '';
    var retryAfter = parseRetryAfter(res.headers.get('Retry-After'));
    var parse = type.indexOf('json') >= 0 ? res.json().catch(function () { return null; }) : Promise.resolve(null);
    return parse.then(function (body) {
      body = body || {};
      var title = typeof body.title === 'string' && body.title ? body.title : defaultTitle(res.status);
      var detail = typeof body.detail === 'string' ? body.detail : '';
      return new ApiError(res.status, title, detail, retryAfter, body.errors);
    });
  }

  function request(method, path, options) {
    options = options || {};
    var url = buildUrl(path, options.params);
    var attempt = 0;

    function once() {
      var ctrl = new AbortController();
      var timedOut = false;
      var timer = setTimeout(function () { timedOut = true; ctrl.abort(); }, TIMEOUT_MS);
      var outer = options.signal;
      var forward = function () { ctrl.abort(); };
      if (outer) {
        if (outer.aborted) ctrl.abort();
        else outer.addEventListener('abort', forward, { once: true });
      }
      var init = {
        method: method,
        headers: { 'Accept': 'application/json, application/problem+json' },
        credentials: 'same-origin',
        signal: ctrl.signal
      };
      if (options.fresh) init.cache = 'no-cache';
      if (options.body !== undefined) {
        init.headers['Content-Type'] = 'application/json';
        init.body = JSON.stringify(options.body);
      }

      function cleanup() {
        clearTimeout(timer);
        if (outer) outer.removeEventListener('abort', forward);
      }

      return window.fetch(url, init).then(function (res) {
        cleanup();
        if (res.ok) {
          if (res.status === 204) return null;
          return res.json();
        }
        return readProblem(res).then(function (err) {
          var canRetry = method === 'GET' && res.status === 429 && attempt === 0
            && err.retryAfter !== null && err.retryAfter <= MAX_AUTO_RETRY_SECONDS;
          if (canRetry) {
            attempt++;
            return wait(err.retryAfter, outer).then(once);
          }
          throw err;
        });
      }, function (err) {
        cleanup();
        if (timedOut) throw new ApiError(0, 'Request timed out', 'The server took too long to answer. Try again.', null);
        if (isAbort(err)) throw err;
        throw new ApiError(0, 'Network error', 'Could not reach the server. Check your connection and try again.', null);
      });
    }

    return once();
  }

  var IH = window.IPAHub = window.IPAHub || {};
  IH.api = {
    get: function (path, params, signal, opts) {
      return request('GET', path, { params: params, signal: signal, fresh: !!(opts && opts.fresh) });
    },
    post: function (path, body, signal) { return request('POST', path, { body: body, signal: signal }); },
    url: buildUrl,
    isAbort: isAbort,
    parseRetryAfter: parseRetryAfter,
    ApiError: ApiError
  };
})(window);
