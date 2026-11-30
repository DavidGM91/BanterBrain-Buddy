using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;

/// <summary>
/// CODING RULES:
/// •	Local variables, private instance, static fields and method parameters should be camelCase.
/// •	Methods, constants, properties, events and classes should be PascalCase.
/// </summary>

namespace BanterBrain_Buddy
{

    public class Authorization(string code)
    {
        public string Code { get; } = code;
    }

    public class TwitchAuthWebserver
    {
        private static readonly log4net.ILog _bBBlog = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        private readonly HttpListener _listener;
        private readonly string _configuredRedirectUri;
        private string _lastError;

        public string LastError => _lastError;

        //HttpListener URL prefixes conflict machine-wide. An abandoned authorization attempt (browser
        //closed before approving, or Broadcaster and Bot authorized back-to-back) leaves the previous
        //listener's prefix still registered, so the next Start() throws "conflicts with an existing
        //registration" and the browser falls through to an HTTP.sys 404 page. Keep a single static
        //handle so every new server can release the old registration before listening again.
        private static HttpListener _activeListener;

        private static void ReleaseActiveListener()
        {
            var old = _activeListener;
            if (old == null) return;
            _activeListener = null;
            try { if (old.IsListening) old.Stop(); } catch (Exception ex) { _bBBlog.Debug("Stop previous listener: " + ex.Message); }
            try { old.Abort(); } catch { }
            try { old.Close(); } catch { }
        }

        public TwitchAuthWebserver(string uri)
        {
            ReleaseActiveListener();
            _listener = new HttpListener();
            _configuredRedirectUri = string.IsNullOrWhiteSpace(uri) ? "http://localhost:8080" : uri.TrimEnd('/');
            string prefix = _configuredRedirectUri + "/";
            _bBBlog.Info("Listening on: " + prefix);
            _listener.Prefixes.Add(prefix);
            _activeListener = _listener;
        }

        public async Task<Authorization> AuthorizationListen()
        {
            _bBBlog.Info("Authorization code OAUTH starting");
            try
            {
                StartListenerOrThrow();
            }
            catch (HttpListenerException ex)
            {
                _lastError = $"Failed to start local web server on {_configuredRedirectUri} ({ex.Message}). The port may be in use by another program. In BanterBrain Buddy Settings, choose a different port under Webserver Config (e.g. http://localhost:9080) and update your Twitch Developer Console.";
                _bBBlog.Error(_lastError);
                return null;
            }
            var result = await OnAuthorizationRequest();
            return result;
        }

        public async Task<Authorization> ImplicitListen()
        {
            _bBBlog.Info("Implicit grant OAUTH starting");
            try
            {
                StartListenerOrThrow();
            }
            catch (HttpListenerException ex)
            {
                _lastError = $"Failed to start local web server on {_configuredRedirectUri} ({ex.Message}). The port may be in use by another program. In BanterBrain Buddy Settings, choose a different port under Webserver Config (e.g. http://localhost:9080) and update your Twitch Developer Console.";
                _bBBlog.Error(_lastError);
                return null;
            }
            var result = await OnImplicitRequest();
            return result;
        }

        //If Start still fails after the previous registration was released (a stray BanterBrain process
        //or another app holds the port), free our own half-registered listener so it doesn't linger and
        //surface as a 404, then rethrow so the UI reports the real reason.
        private void StartListenerOrThrow()
        {
            try
            {
                _listener.Start();
            }
            catch (HttpListenerException ex)
            {
                _bBBlog.Error("Failed to start auth listener: " + ex.Message);
                ReleaseCurrentListener();
                throw;
            }
        }

        //Fully deregister the HTTP.sys prefix (Stop alone is not enough) and clear the static handle.
        private void ReleaseCurrentListener()
        {
            try { if (_listener.IsListening) _listener.Stop(); } catch { }
            try { _listener.Abort(); } catch { }
            try { _listener.Close(); } catch { }
            if (ReferenceEquals(_activeListener, _listener))
                _activeListener = null;
        }

        public void Stop()
        {
            _bBBlog.Debug("Stopping listener");
            ReleaseCurrentListener();
        }

        private async Task<Authorization> OnImplicitRequest()
        {
            bool firstTime = true;
            while (_listener.IsListening)
            {
                try
                {
                    HttpListenerContext ctx = await _listener.GetContextAsync();
                    var req = ctx.Request;
                    var resp = ctx.Response;

                    string error = req.QueryString["error"];
                    string errorDescription = req.QueryString["error_description"];
                    string requestedUrl = req.Url?.ToString();

                    // If Twitch returned an error parameter directly in the query string
                    if (!string.IsNullOrEmpty(error))
                    {
                        _lastError = !string.IsNullOrEmpty(errorDescription) ? $"{error}: {errorDescription}" : error;
                        _bBBlog.Warn($"Twitch OAuth returned error: {_lastError}");
                        ServeHtml(resp, GetErrorHtml(error, errorDescription, requestedUrl, _configuredRedirectUri));
                        return null;
                    }

                    // In implicit flow, Twitch returns the token in the URL fragment (#access_token=...).
                    // Browsers never send fragments to the server. The first request serves an intermediate
                    // page that converts '#' into '?' so the browser requests again with the token as a query parameter.
                    if (firstTime && string.IsNullOrEmpty(req.QueryString["access_token"]))
                    {
                        firstTime = false;
                        ServeHtml(resp, GetImplicitLoaderHtml());
                    }
                    else if (!string.IsNullOrEmpty(req.QueryString["access_token"]))
                    {
                        _bBBlog.Info("OAuth Implicit grant succeeded! Received access token.");
                        ServeHtml(resp, GetSuccessHtml());
                        return new Authorization(req.QueryString["access_token"]);
                    }
                    else
                    {
                        _lastError = "No access_token found in callback query string.";
                        _bBBlog.Warn(_lastError);
                        ServeHtml(resp, GetErrorHtml("missing_token", "No access token was received from Twitch in the callback request.", requestedUrl, _configuredRedirectUri));
                        return null;
                    }
                }
                catch (Exception ex)
                {
                    _bBBlog.Error("Webserver implicit request error: " + ex.Message);
                    ReleaseCurrentListener();
                    return null;
                }
            }
            return null;
        }

        //this for general authorization style requests
        private async Task<Authorization> OnAuthorizationRequest()
        {
            while (_listener.IsListening)
            {
                try
                {
                    HttpListenerContext ctx = await _listener.GetContextAsync();
                    var req = ctx.Request;
                    var resp = ctx.Response;

                    string error = req.QueryString["error"];
                    string errorDescription = req.QueryString["error_description"];
                    string requestedUrl = req.Url?.ToString();

                    if (!string.IsNullOrEmpty(error))
                    {
                        _lastError = !string.IsNullOrEmpty(errorDescription) ? $"{error}: {errorDescription}" : error;
                        _bBBlog.Warn($"Twitch OAuth returned error: {_lastError}");
                        ServeHtml(resp, GetErrorHtml(error, errorDescription, requestedUrl, _configuredRedirectUri));
                        return null;
                    }

                    if (!string.IsNullOrEmpty(req.QueryString["code"]))
                    {
                        _bBBlog.Info("OAuth Authorization code grant succeeded!");
                        ServeHtml(resp, GetSuccessHtml());
                        return new Authorization(req.QueryString["code"]);
                    }

                    _lastError = "No code found in callback query string.";
                    _bBBlog.Warn(_lastError);
                    ServeHtml(resp, GetErrorHtml("missing_code", "No authorization code was found in the response from Twitch.", requestedUrl, _configuredRedirectUri));
                    return null;
                }
                catch (Exception ex)
                {
                    _bBBlog.Error("Webserver authorization request error: " + ex.Message);
                    ReleaseCurrentListener();
                    return null;
                }
            }
            return null;
        }

        private static void ServeHtml(HttpListenerResponse resp, string html, HttpStatusCode statusCode = HttpStatusCode.OK)
        {
            try
            {
                resp.StatusCode = (int)statusCode;
                resp.ContentType = "text/html; charset=utf-8";
                byte[] encoded = Encoding.UTF8.GetBytes(html);
                resp.ContentLength64 = encoded.Length;
                resp.OutputStream.Write(encoded, 0, encoded.Length);
                resp.OutputStream.Flush();
                resp.OutputStream.Close();
            }
            catch (Exception ex)
            {
                _bBBlog.Debug("Error serving HTML response: " + ex.Message);
            }
        }

        private static string GetImplicitLoaderHtml()
        {
            return @"<!DOCTYPE html>
<html lang=""en"">
<head>
    <meta charset=""utf-8"">
    <meta name=""viewport"" content=""width=device-width, initial-scale=1.0"">
    <title>Connecting to Twitch - BanterBrain Buddy</title>
    <style>
        :root {
            --bg-color: #0e0e10;
            --card-bg: #18181b;
            --border-color: #2d2d35;
            --text-color: #efeff1;
            --text-muted: #adadb8;
            --twitch-purple: #9146FF;
            --twitch-purple-hover: #772ce8;
        }
        * { box-sizing: border-box; margin: 0; padding: 0; }
        body {
            font-family: -apple-system, BlinkMacSystemFont, ""Segoe UI"", Roboto, Helvetica, Arial, sans-serif;
            background-color: var(--bg-color);
            color: var(--text-color);
            display: flex;
            align-items: center;
            justify-content: center;
            min-height: 100vh;
            padding: 20px;
        }
        .card {
            background: var(--card-bg);
            border: 1px solid var(--border-color);
            border-radius: 16px;
            padding: 40px;
            text-align: center;
            max-width: 480px;
            width: 100%;
            box-shadow: 0 16px 36px rgba(0, 0, 0, 0.6);
        }
        .spinner {
            border: 4px solid rgba(255, 255, 255, 0.1);
            border-left-color: var(--twitch-purple);
            border-radius: 50%;
            width: 48px;
            height: 48px;
            animation: spin 0.9s linear infinite;
            margin: 0 auto 24px;
        }
        @keyframes spin { 0% { transform: rotate(0deg); } 100% { transform: rotate(360deg); } }
        h2 { font-size: 20px; font-weight: 700; margin-bottom: 8px; color: #ffffff; }
        p { color: var(--text-muted); font-size: 14px; line-height: 1.5; }
        .btn-link {
            display: none;
            margin-top: 20px;
            background: var(--twitch-purple);
            color: #ffffff;
            text-decoration: none;
            font-weight: 600;
            font-size: 14px;
            padding: 10px 18px;
            border-radius: 8px;
            border: none;
            cursor: pointer;
            transition: background 0.2s;
        }
        .btn-link:hover { background: var(--twitch-purple-hover); }
    </style>
</head>
<body>
    <div class=""card"">
        <div class=""spinner"" id=""spinner-anim""></div>
        <h2 id=""loader-title"">Processing Twitch Authorization</h2>
        <p id=""status-msg"">Exchanging credentials with BanterBrain Buddy. Please wait a moment...</p>
        <a id=""loader-btn"" href=""https://dev.twitch.tv/console/apps"" target=""_blank"" rel=""noopener noreferrer"" class=""btn-link"">
            Open Twitch Developer Console
        </a>
    </div>
    <script>
        (function() {
            var hash = window.location.hash;
            var search = window.location.search;
            if (hash && hash.length > 1) {
                var fragment = hash.substring(1);
                var delimiter = search ? '&' : '?';
                var newUrl = window.location.pathname + (search || '') + delimiter + fragment;
                window.location.replace(newUrl);
            } else if (!search) {
                setTimeout(function() {
                    var spinner = document.getElementById('spinner-anim');
                    if (spinner) spinner.style.display = 'none';
                    var title = document.getElementById('loader-title');
                    if (title) title.innerText = 'No Authorization Request Detected';
                    var msg = document.getElementById('status-msg');
                    if (msg) msg.innerHTML = 'This callback URL was opened without active authorization credentials.<br><br>To authorize your account, open <strong>BanterBrain Buddy &rarr; Settings &rarr; Streaming settings &rarr; Twitch</strong> and click <strong>Authorize to Twitch</strong>.';
                    var btn = document.getElementById('loader-btn');
                    if (btn) btn.style.display = 'inline-flex';
                }, 4000);
            }
        })();
    </script>
</body>
</html>";
        }

        private static string GetSuccessHtml()
        {
            return @"<!DOCTYPE html>
<html lang=""en"">
<head>
    <meta charset=""utf-8"">
    <meta name=""viewport"" content=""width=device-width, initial-scale=1.0"">
    <title>Twitch Authorization Successful - BanterBrain Buddy</title>
    <style>
        :root {
            --bg-color: #0e0e10;
            --card-bg: #18181b;
            --border-color: #2d2d35;
            --text-color: #efeff1;
            --text-muted: #adadb8;
            --twitch-purple: #9146FF;
            --success-green: #00f59b;
            --success-bg: rgba(0, 245, 155, 0.1);
        }
        * { box-sizing: border-box; margin: 0; padding: 0; }
        body {
            font-family: -apple-system, BlinkMacSystemFont, ""Segoe UI"", Roboto, Helvetica, Arial, sans-serif;
            background-color: var(--bg-color);
            color: var(--text-color);
            display: flex;
            align-items: center;
            justify-content: center;
            min-height: 100vh;
            padding: 24px;
        }
        .card {
            background: var(--card-bg);
            border: 1px solid var(--border-color);
            border-radius: 16px;
            padding: 40px;
            text-align: center;
            max-width: 540px;
            width: 100%;
            box-shadow: 0 16px 36px rgba(0, 0, 0, 0.6);
        }
        .icon-circle {
            width: 64px;
            height: 64px;
            background: var(--success-bg);
            border: 2px solid var(--success-green);
            border-radius: 50%;
            display: flex;
            align-items: center;
            justify-content: center;
            margin: 0 auto 20px;
            color: var(--success-green);
        }
        .badge {
            display: inline-block;
            background: rgba(0, 245, 155, 0.15);
            color: var(--success-green);
            font-size: 13px;
            font-weight: 600;
            padding: 4px 14px;
            border-radius: 999px;
            margin-bottom: 14px;
        }
        h1 { font-size: 24px; font-weight: 700; color: #ffffff; margin-bottom: 10px; }
        p { color: var(--text-muted); font-size: 14px; line-height: 1.6; margin-bottom: 20px; }
        .tip-box {
            background: rgba(255, 255, 255, 0.04);
            border: 1px solid var(--border-color);
            border-radius: 10px;
            padding: 16px;
            text-align: left;
            font-size: 13px;
            color: #d1d1db;
            margin-top: 20px;
        }
        .tip-box strong { color: #ffffff; }
    </style>
</head>
<body>
    <div class=""card"">
        <div class=""icon-circle"">
            <svg width=""32"" height=""32"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""3"" stroke-linecap=""round"" stroke-linejoin=""round"">
                <polyline points=""20 6 9 17 4 12""></polyline>
            </svg>
        </div>
        <div class=""badge"">Authorization Succeeded</div>
        <h1>Twitch Connected Successfully!</h1>
        <p>BanterBrain Buddy has received your authorization token. You can safely close this browser window and return to the application.</p>
        <div class=""tip-box"">
            <strong>Important Tip for Bot Accounts:</strong><br>
            If you plan to authorize a secondary <em>Bot Account</em> next, please <strong>log out of Twitch</strong> in this browser first before clicking <strong>Authorize to Twitch</strong> under the Bot Account box, otherwise Twitch will authorize the current broadcaster account again.
        </div>
    </div>
</body>
</html>";
        }

        private struct ErrorPresentation
        {
            public string PageTitle;
            public string BadgeText;
            public string BadgeColor;
            public string BadgeBg;
            public string IconSvg;
            public string Heading;
            public string Subtitle;
            public string BannerHtml;
            public string MiddleCardHtml;
            public string StepsTitle;
            public string StepsHtml;
            public string ActionsHtml;
        }

        private static string ToHttpsUrl(string url)
        {
            if (!string.IsNullOrWhiteSpace(url) && url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                return "https://" + url.Substring("http://".Length);
            }
            return url ?? "https://localhost:8080";
        }

        private static string GetErrorHtml(string error, string errorDescription, string requestedUrl, string configuredUri)
        {
            string normalizedConfiguredUri = configuredUri ?? "http://localhost:8080";
            string encError = WebUtility.HtmlEncode(error ?? "unknown_error");
            string encDescription = WebUtility.HtmlEncode(errorDescription ?? "An error occurred during Twitch authorization.");
            string encConfiguredUri = WebUtility.HtmlEncode(normalizedConfiguredUri);
            string encHttpsConfiguredUri = WebUtility.HtmlEncode(ToHttpsUrl(normalizedConfiguredUri));

            string requestedBaseUrl = "";
            if (!string.IsNullOrWhiteSpace(requestedUrl) && Uri.TryCreate(requestedUrl, UriKind.Absolute, out var reqUriObj))
            {
                requestedBaseUrl = reqUriObj.GetLeftPart(UriPartial.Path);
            }
            else
            {
                requestedBaseUrl = requestedUrl ?? "";
            }
            string encRequestedBaseUrl = WebUtility.HtmlEncode(requestedBaseUrl);

            string normError = (error ?? "").Trim().ToLowerInvariant();

            ErrorPresentation ep = normError switch
            {
                "redirect_mismatch" => BuildRedirectMismatchPresentation(encConfiguredUri, encHttpsConfiguredUri, encRequestedBaseUrl),
                "invalid_client" => BuildInvalidClientPresentation(encConfiguredUri, encHttpsConfiguredUri),
                "access_denied" => BuildAccessDeniedPresentation(),
                "invalid_scope" => BuildInvalidScopePresentation(encConfiguredUri),
                "unauthorized_client" => BuildUnauthorizedClientPresentation(encConfiguredUri, encHttpsConfiguredUri),
                "unsupported_response_type" => BuildUnsupportedResponseTypePresentation(encConfiguredUri),
                "server_error" or "temporarily_unavailable" => BuildServerErrorPresentation(normError),
                "missing_token" or "missing_code" or "no_token" => BuildMissingTokenPresentation(),
                _ => BuildGenericErrorPresentation(encError, encDescription, encConfiguredUri, encHttpsConfiguredUri)
            };

            return $@"<!DOCTYPE html>
<html lang=""en"">
<head>
    <meta charset=""utf-8"">
    <meta name=""viewport"" content=""width=device-width, initial-scale=1.0"">
    <title>{ep.PageTitle} - BanterBrain Buddy</title>
    <style>
        :root {{
            --bg-color: #0e0e10;
            --card-bg: #18181b;
            --border-color: #2d2d35;
            --text-color: #efeff1;
            --text-muted: #adadb8;
            --twitch-purple: #9146FF;
            --twitch-purple-hover: #772ce8;
            --error-red: #ff4f4d;
            --error-bg: rgba(255, 79, 77, 0.1);
            --error-border: rgba(255, 79, 77, 0.35);
            --warning-amber: #ffcc00;
            --warning-bg: rgba(255, 180, 0, 0.1);
            --warning-border: rgba(255, 180, 0, 0.35);
            --code-bg: #09090b;
            --teal-accent: #5ce1e6;
            --success-green: #00f59b;
        }}
        * {{ box-sizing: border-box; margin: 0; padding: 0; }}
        body {{
            font-family: -apple-system, BlinkMacSystemFont, ""Segoe UI"", Roboto, Helvetica, Arial, sans-serif;
            background-color: var(--bg-color);
            color: var(--text-color);
            line-height: 1.6;
            min-height: 100vh;
            display: flex;
            align-items: center;
            justify-content: center;
            padding: 24px 16px;
        }}
        .container {{
            width: 100%;
            max-width: 740px;
            background: var(--card-bg);
            border: 1px solid var(--border-color);
            border-radius: 16px;
            padding: 36px 40px;
            box-shadow: 0 20px 48px rgba(0, 0, 0, 0.65);
        }}
        .badge {{
            display: inline-flex;
            align-items: center;
            gap: 6px;
            background: {ep.BadgeBg};
            color: {ep.BadgeColor};
            font-size: 13px;
            font-weight: 600;
            padding: 4px 12px;
            border-radius: 999px;
            border: 1px solid {ep.BadgeColor}44;
            margin-bottom: 16px;
        }}
        .header {{
            display: flex;
            align-items: flex-start;
            gap: 16px;
            margin-bottom: 20px;
        }}
        .header-icon {{
            flex-shrink: 0;
            width: 48px;
            height: 48px;
            background: {ep.BadgeBg};
            border: 1px solid {ep.BadgeColor}55;
            border-radius: 12px;
            display: flex;
            align-items: center;
            justify-content: center;
            color: {ep.BadgeColor};
        }}
        h1 {{
            font-size: 24px;
            font-weight: 700;
            color: #ffffff;
            margin-bottom: 6px;
        }}
        .subtitle {{
            color: var(--text-muted);
            font-size: 15px;
            line-height: 1.5;
        }}
        .alert-box {{
            background: rgba(255, 79, 77, 0.08);
            border-left: 4px solid var(--error-red);
            border-radius: 8px;
            padding: 12px 16px;
            margin-bottom: 24px;
            font-size: 14px;
            color: #ff9e9c;
        }}
        .alert-box code {{
            background: rgba(0, 0, 0, 0.35);
            padding: 2px 6px;
            border-radius: 4px;
            color: #ffffff;
        }}
        .banner {{
            border-radius: 10px;
            padding: 14px 18px;
            margin-bottom: 24px;
            font-size: 13.5px;
        }}
        .banner-warning {{
            background: rgba(255, 180, 0, 0.1);
            border: 1px solid rgba(255, 180, 0, 0.35);
            color: #ffe699;
        }}
        .banner-info {{
            background: rgba(145, 70, 255, 0.1);
            border: 1px solid rgba(145, 70, 255, 0.35);
            color: #dcd0ff;
        }}
        .banner-danger {{
            background: rgba(255, 79, 77, 0.1);
            border: 1px solid rgba(255, 79, 77, 0.35);
            color: #ffb3b2;
        }}
        .banner-title {{
            display: flex;
            align-items: center;
            gap: 8px;
            font-weight: 700;
            font-size: 14.5px;
            margin-bottom: 6px;
        }}
        .strike-text {{
            text-decoration: line-through;
            color: #ff8585;
            background: rgba(0,0,0,0.3);
            padding: 2px 6px;
            border-radius: 4px;
        }}
        .correct-text {{
            color: #00f59b;
            font-weight: 700;
            background: rgba(0,0,0,0.3);
            padding: 2px 6px;
            border-radius: 4px;
        }}
        .diff-grid {{
            display: grid;
            grid-template-columns: 1fr;
            gap: 12px;
            margin-bottom: 28px;
        }}
        .diff-card {{
            background: var(--code-bg);
            border: 1px solid var(--border-color);
            border-radius: 10px;
            padding: 14px 16px;
        }}
        .diff-label {{
            font-size: 12px;
            font-weight: 700;
            text-transform: uppercase;
            letter-spacing: 0.6px;
            margin-bottom: 8px;
            display: flex;
            align-items: center;
            justify-content: space-between;
        }}
        .diff-label.expected {{ color: var(--teal-accent); }}
        .diff-label.received {{ color: var(--error-red); }}
        .url-box {{
            display: flex;
            align-items: center;
            justify-content: space-between;
            gap: 12px;
            background: rgba(255, 255, 255, 0.04);
            border-radius: 6px;
            padding: 8px 12px;
        }}
        code {{
            font-family: ui-monospace, SFMono-Regular, ""SF Mono"", Menlo, Consolas, monospace;
            font-size: 13.5px;
            color: #f1f1f1;
            word-break: break-all;
        }}
        .copy-btn {{
            background: var(--twitch-purple);
            color: #ffffff;
            border: none;
            border-radius: 6px;
            padding: 6px 14px;
            font-size: 12px;
            font-weight: 600;
            cursor: pointer;
            transition: all 0.2s ease;
            white-space: nowrap;
            display: inline-flex;
            align-items: center;
            gap: 6px;
        }}
        .copy-btn:hover {{ background: var(--twitch-purple-hover); }}
        .copy-btn.copied {{
            background: #1f8b4d;
            color: #ffffff;
        }}
        .section-title {{
            font-size: 16px;
            font-weight: 700;
            color: #ffffff;
            margin-bottom: 12px;
            display: flex;
            align-items: center;
            gap: 8px;
        }}
        .steps {{
            list-style: none;
            counter-reset: step-counter;
            margin-bottom: 28px;
        }}
        .steps li {{
            counter-increment: step-counter;
            position: relative;
            padding-left: 36px;
            margin-bottom: 14px;
            font-size: 14px;
            color: #d1d1db;
            line-height: 1.5;
        }}
        .steps li::before {{
            content: counter(step-counter);
            position: absolute;
            left: 0;
            top: 2px;
            width: 22px;
            height: 22px;
            background: #2d2d35;
            color: #efeff1;
            border-radius: 50%;
            display: flex;
            align-items: center;
            justify-content: center;
            font-size: 12px;
            font-weight: 700;
        }}
        .steps strong {{ color: #ffffff; }}
        .actions {{
            display: flex;
            flex-wrap: wrap;
            gap: 12px;
            padding-top: 16px;
            border-top: 1px solid var(--border-color);
        }}
        .btn {{
            display: inline-flex;
            align-items: center;
            gap: 8px;
            font-weight: 600;
            font-size: 14px;
            padding: 10px 18px;
            border-radius: 8px;
            text-decoration: none;
            cursor: pointer;
            transition: background 0.2s;
            border: none;
        }}
        .btn-primary {{
            background: var(--twitch-purple);
            color: #ffffff;
        }}
        .btn-primary:hover {{ background: var(--twitch-purple-hover); }}
        .btn-secondary {{
            background: #2d2d35;
            color: #efeff1;
        }}
        .btn-secondary:hover {{ background: #3d3d47; }}
    </style>
</head>
<body>
    <div class=""container"">
        <div class=""badge"">{ep.BadgeText}</div>

        <div class=""header"">
            <div class=""header-icon"">
                {ep.IconSvg}
            </div>
            <div>
                <h1>{ep.Heading}</h1>
                <div class=""subtitle"">{ep.Subtitle}</div>
            </div>
        </div>

        <div class=""alert-box"">
            <strong>Error details:</strong> <code>{encError}</code> &mdash; {encDescription}
        </div>

        {ep.BannerHtml}

        {ep.MiddleCardHtml}

        <div class=""section-title"">
            <svg width=""18"" height=""18"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round""><path d=""M14.7 6.3a1 1 0 0 0 0 1.4l1.6 1.6a1 1 0 0 0 1.4 0l3.77-3.77a6 6 0 0 1-7.94 7.94l-6.91 6.91a2.12 2.12 0 0 1-3-3l6.91-6.91a6 6 0 0 1 7.94-7.94l-3.76 3.76z""></path></svg>
            {ep.StepsTitle}
        </div>

        <ol class=""steps"">
            {ep.StepsHtml}
        </ol>

        <div class=""actions"">
            {ep.ActionsHtml}
        </div>
    </div>

    <script>
        function copyExpectedUrl() {{
            var el = document.getElementById('expected-uri');
            if (!el) return;
            var url = el.innerText.trim();
            var btn = document.getElementById('copy-btn');
            if (navigator.clipboard && navigator.clipboard.writeText) {{
                navigator.clipboard.writeText(url).then(onCopied).catch(fallbackCopy);
            }} else {{
                fallbackCopy();
            }}

            function fallbackCopy() {{
                var ta = document.createElement('textarea');
                ta.value = url;
                ta.style.position = 'fixed';
                ta.style.opacity = '0';
                document.body.appendChild(ta);
                ta.select();
                try {{ document.execCommand('copy'); onCopied(); }} catch(e) {{}}
                document.body.removeChild(ta);
            }}

            function onCopied() {{
                if (!btn) return;
                var oldHtml = btn.innerHTML;
                btn.classList.add('copied');
                btn.innerHTML = '&#10003; Copied!';
                setTimeout(function() {{
                    btn.classList.remove('copied');
                    btn.innerHTML = oldHtml;
                }}, 2000);
            }}
        }}
    </script>
</body>
</html>";
        }

        private static ErrorPresentation BuildRedirectMismatchPresentation(string encConfiguredUri, string encHttpsConfiguredUri, string encRequestedBaseUrl)
        {
            bool hasRedirectSuffix = encRequestedBaseUrl.IndexOf("/redirect", StringComparison.OrdinalIgnoreCase) >= 0;

            string banner = "";
            if (hasRedirectSuffix)
            {
                banner += $@"
            <div class=""banner banner-warning"">
                <div class=""banner-title"">
                    <svg width=""18"" height=""18"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round""><circle cx=""12"" cy=""12"" r=""10""></circle><line x1=""12"" y1=""8"" x2=""12"" y2=""12""></line><line x1=""12"" y1=""16"" x2=""12.01"" y2=""16""></line></svg>
                    Likely Root Cause Detected: Extra <code>/redirect/</code> Path
                </div>
                <p>Your browser was sent to <code>{encRequestedBaseUrl}</code> which contains <code>/redirect/</code> at the end. Twitch requires the Redirect URL in the developer console to match BanterBrain Buddy's setting <strong>verbatim</strong> (character-for-character, with no extra paths).</p>
                <p style=""margin-top: 6px;"">In your Twitch Developer Console, change: <br>
                <span class=""strike-text"">{encRequestedBaseUrl}</span> &rarr; <span class=""correct-text"">{encConfiguredUri}</span></p>
            </div>";
            }

            banner += $@"
            <div class=""banner banner-info"">
                <div class=""banner-title"">
                    <svg width=""18"" height=""18"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round""><circle cx=""12"" cy=""12"" r=""10""></circle><line x1=""12"" y1=""16"" x2=""12"" y2=""12""></line><line x1=""12"" y1=""8"" x2=""12.01"" y2=""8""></line></svg>
                    Twitch Complaining That the URL Must Be HTTPS?
                </div>
                <p>Twitch's application creation form often rejects plain <code>http://</code> URLs. Workaround: first create/add the redirect URL using <code>{encHttpsConfiguredUri}</code> (with <strong>https</strong>) and save, then edit that Redirect URL under <strong>Manage</strong> to remove the <code>s</code> (<span class=""correct-text"">{encConfiguredUri}</span>) and save again.</p>
            </div>";

            string middleCards = $@"
        <div class=""diff-grid"">
            <div class=""diff-card"">
                <div class=""diff-label expected"">
                    <span>Expected OAuth Redirect URL (BanterBrain Buddy)</span>
                    <span style=""font-size: 11px; text-transform: none; color: var(--text-muted);"">Required in Twitch Console</span>
                </div>
                <div class=""url-box"">
                    <code id=""expected-uri"">{encConfiguredUri}</code>
                    <button class=""copy-btn"" id=""copy-btn"" onclick=""copyExpectedUrl()"">
                        <svg width=""14"" height=""14"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round""><rect x=""9"" y=""9"" width=""13"" height=""13"" rx=""2"" ry=""2""></rect><path d=""M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1""></path></svg>
                        Copy URL
                    </button>
                </div>
            </div>

            <div class=""diff-card"">
                <div class=""diff-label received"">
                    <span>URL Received by Local Webserver</span>
                    <span style=""font-size: 11px; text-transform: none; color: var(--text-muted);"">Browser Hit</span>
                </div>
                <div class=""url-box"">
                    <code>{encRequestedBaseUrl}</code>
                </div>
            </div>
        </div>";

            string steps = $@"
            <li>
                <strong>Open your Twitch Developer Applications:</strong> Click the button below to go to <a href=""https://dev.twitch.tv/console/apps"" target=""_blank"" rel=""noopener noreferrer"" style=""color: #bf94ff;"">https://dev.twitch.tv/console/apps</a>.
            </li>
            <li>
                <strong>Manage your application:</strong> Locate your BanterBrain Buddy application and click <strong>Manage</strong> on the right.
            </li>
            <li>
                <strong>Check OAuth Redirect URLs:</strong> Scroll down to the <strong>OAuth Redirect URLs</strong> field.
            </li>
            <li>
                <strong>Add the exact URL:</strong> Enter <code>{encConfiguredUri}</code> into the box and click <strong>Add</strong>. <em>(If Twitch requires <code>https://</code>, add <code>{encHttpsConfiguredUri}</code> and save first, then edit the saved URL to remove the <code>s</code> so it becomes <code>{encConfiguredUri}</code> and save again.)</em>
            </li>
            <li>
                <strong>Remove incorrect URLs:</strong> If you see an entry containing <code>/redirect/</code> or <code>/redirect</code> (such as <code>{encRequestedBaseUrl}</code>), remove it so only <code>{encConfiguredUri}</code> is used.
            </li>
            <li>
                <strong>Save changes:</strong> Scroll to the very bottom of the Twitch page and click the <strong>Save</strong> button.
            </li>
            <li>
                <strong>Try again:</strong> Return to <strong>BanterBrain Buddy &rarr; Settings &rarr; Streaming settings &rarr; Twitch</strong> and click <strong>Authorize to Twitch</strong> again.
            </li>";

            string actions = $@"
            <a href=""https://dev.twitch.tv/console/apps"" target=""_blank"" rel=""noopener noreferrer"" class=""btn btn-primary"">
                <svg width=""16"" height=""16"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round""><path d=""M18 13v6a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h6""></path><polyline points=""15 3 21 3 21 9""></polyline><line x1=""10"" y1=""14"" x2=""21"" y2=""3""></line></svg>
                Open Twitch Developer Console
            </a>
            <button class=""btn btn-secondary"" onclick=""copyExpectedUrl()"">
                Copy Expected Redirect URL
            </button>";

            return new ErrorPresentation
            {
                PageTitle = "OAuth Redirect URL Mismatch",
                BadgeText = "OAuth Redirect Mismatch",
                BadgeColor = "var(--warning-amber)",
                BadgeBg = "var(--warning-bg)",
                IconSvg = @"<svg width=""24"" height=""24"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2.5"" stroke-linecap=""round"" stroke-linejoin=""round""><circle cx=""12"" cy=""12"" r=""10""></circle><line x1=""12"" y1=""8"" x2=""12"" y2=""12""></line><line x1=""12"" y1=""16"" x2=""12.01"" y2=""16""></line></svg>",
                Heading = "OAuth Redirect URL Mismatch",
                Subtitle = "Twitch rejected the authorization request because the <strong>OAuth Redirect URL</strong> configured in your Twitch Developer Application does not match BanterBrain Buddy.",
                BannerHtml = banner,
                MiddleCardHtml = middleCards,
                StepsTitle = "How to Fix This in Twitch Developer Console",
                StepsHtml = steps,
                ActionsHtml = actions
            };
        }

        private static ErrorPresentation BuildInvalidClientPresentation(string encConfiguredUri, string encHttpsConfiguredUri)
        {
            string banner = @"
            <div class=""banner banner-danger"">
                <div class=""banner-title"">
                    <svg width=""18"" height=""18"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round""><path d=""M21 2l-2 2m-7.61 7.61a5.5 5.5 0 1 1-7.778 7.778 5.5 5.5 0 0 1 7.777-7.777zm0 0L15.5 7.5m0 0l3 3L22 7l-3-3m-3.5 3.5L19 4""></path></svg>
                    Client ID Not Found on Twitch
                </div>
                <p>Twitch does not recognize the Client ID sent by BanterBrain Buddy. This happens when the Client ID is mistyped, missing, still using a placeholder, or the app was deleted from the Twitch console.</p>
            </div>";

            string middleCards = @"
        <div class=""diff-card"" style=""margin-bottom: 24px;"">
            <div class=""diff-label expected"">
                <span>Where to update Client ID in BanterBrain Buddy</span>
            </div>
            <div style=""padding: 10px 12px; background: rgba(255, 255, 255, 0.04); border-radius: 6px; font-size: 13.5px; color: #efeff1;"">
                <strong>Settings</strong> &rarr; <strong>Streaming settings</strong> &rarr; <strong>Twitch</strong> &rarr; <strong>Twitch App Client ID</strong> text box
            </div>
        </div>";

            string steps = $@"
            <li>
                <strong>Open Twitch Developer Applications:</strong> Go to <a href=""https://dev.twitch.tv/console/apps"" target=""_blank"" rel=""noopener noreferrer"" style=""color: #bf94ff;"">https://dev.twitch.tv/console/apps</a> and sign in.
            </li>
            <li>
                <strong>Register or find your application:</strong>
                If you have not registered an app yet, click <strong>Register Your Application</strong> (enter Name: <code>BanterBrain Buddy</code>, OAuth Redirect URL: <code>{encConfiguredUri}</code>, Category: <code>Chat Bot</code>). If Twitch rejects <code>http://</code> as not HTTPS when creating, register it with <code>{encHttpsConfiguredUri}</code> first, then click <strong>Manage</strong> and edit the Redirect URL to remove the <code>s</code> (<code>{encConfiguredUri}</code>) and save.
                If you already have one, click <strong>Manage</strong> next to it.
            </li>
            <li>
                <strong>Copy your Client ID:</strong> Locate the <strong>Client ID</strong> field (a string of ~30 random letters and numbers) and copy it.
            </li>
            <li>
                <strong>Paste into BanterBrain Buddy:</strong> Open <strong>Settings &rarr; Streaming settings &rarr; Twitch</strong> in BanterBrain Buddy, paste your Client ID into the <strong>Twitch App Client ID</strong> box, and click <strong>Save Client ID</strong>.
            </li>
            <li>
                <strong>Try again:</strong> Click <strong>Authorize to Twitch</strong> again.
            </li>";

            string actions = @"
            <a href=""https://dev.twitch.tv/console/apps"" target=""_blank"" rel=""noopener noreferrer"" class=""btn btn-primary"">
                <svg width=""16"" height=""16"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round""><path d=""M18 13v6a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h6""></path><polyline points=""15 3 21 3 21 9""></polyline><line x1=""10"" y1=""14"" x2=""21"" y2=""3""></line></svg>
                Open Twitch Developer Console
            </a>";

            return new ErrorPresentation
            {
                PageTitle = "Invalid Twitch Client ID",
                BadgeText = "Invalid Client ID",
                BadgeColor = "var(--error-red)",
                BadgeBg = "var(--error-bg)",
                IconSvg = @"<svg width=""24"" height=""24"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2.5"" stroke-linecap=""round"" stroke-linejoin=""round""><path d=""M21 2l-2 2m-7.61 7.61a5.5 5.5 0 1 1-7.778 7.778 5.5 5.5 0 0 1 7.777-7.777zm0 0L15.5 7.5m0 0l3 3L22 7l-3-3m-3.5 3.5L19 4""></path></svg>",
                Heading = "Invalid Twitch App Client ID",
                Subtitle = "Twitch rejected the authorization request because the <strong>Client ID</strong> configured in BanterBrain Buddy is invalid or not found.",
                BannerHtml = banner,
                MiddleCardHtml = middleCards,
                StepsTitle = "How to Fix Your Client ID",
                StepsHtml = steps,
                ActionsHtml = actions
            };
        }

        private static ErrorPresentation BuildAccessDeniedPresentation()
        {
            string banner = @"
            <div class=""banner banner-info"">
                <div class=""banner-title"">
                    <svg width=""18"" height=""18"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round""><circle cx=""12"" cy=""12"" r=""10""></circle><line x1=""4.93"" y1=""4.93"" x2=""19.07"" y2=""19.07""></line></svg>
                    Permission Was Cancelled or Denied
                </div>
                <p>BanterBrain Buddy requires permissions to read chat, send messages, and monitor channel point events. Because the authorization prompt was cancelled, BanterBrain Buddy cannot connect to your Twitch account.</p>
            </div>";

            string steps = @"
            <li>
                <strong>Return to BanterBrain Buddy:</strong> Switch back to the BanterBrain Buddy application window.
            </li>
            <li>
                <strong>Open Twitch Settings:</strong> Go to <strong>Settings &rarr; Streaming settings &rarr; Twitch</strong>.
            </li>
            <li>
                <strong>Click Authorize:</strong> Click <strong>Authorize to Twitch</strong> under Broadcaster Account (or Bot Account).
            </li>
            <li>
                <strong>Approve on Twitch:</strong> When the browser prompt opens, confirm you are signed into the intended Twitch account, then click the purple <strong>Authorize</strong> button at the bottom (do not click Cancel).
            </li>";

            string actions = @"
            <a href=""https://www.twitch.tv"" target=""_blank"" rel=""noopener noreferrer"" class=""btn btn-primary"">
                <svg width=""16"" height=""16"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round""><path d=""M21 2H3v16h5v4l4-4h5l4-4V2zm-10 9V7m5 4V7""></path></svg>
                Open Twitch
            </a>";

            return new ErrorPresentation
            {
                PageTitle = "Authorization Denied",
                BadgeText = "Authorization Cancelled",
                BadgeColor = "#bf94ff",
                BadgeBg = "rgba(145, 70, 255, 0.15)",
                IconSvg = @"<svg width=""24"" height=""24"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2.5"" stroke-linecap=""round"" stroke-linejoin=""round""><circle cx=""12"" cy=""12"" r=""10""></circle><line x1=""4.93"" y1=""4.93"" x2=""19.07"" y2=""19.07""></line></svg>",
                Heading = "Twitch Authorization Cancelled",
                Subtitle = "You cancelled the authorization request or denied permission on Twitch.",
                BannerHtml = banner,
                MiddleCardHtml = "",
                StepsTitle = "How to Authorize Successfully",
                StepsHtml = steps,
                ActionsHtml = actions
            };
        }

        private static ErrorPresentation BuildInvalidScopePresentation(string encConfiguredUri)
        {
            string banner = @"
            <div class=""banner banner-warning"">
                <div class=""banner-title"">
                    <svg width=""18"" height=""18"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round""><polygon points=""12 2 2 7 12 12 22 7 12 2""></polygon><polyline points=""2 17 12 22 22 17""></polyline><polyline points=""2 12 12 17 22 12""></polyline></svg>
                    Permission Scope Rejected by Twitch
                </div>
                <p>Twitch rejected one or more of the requested permission scopes. This typically happens if Twitch deprecated an API scope or your application type lacks permission for specific scopes.</p>
            </div>";

            string steps = @"
            <li>
                <strong>Update BanterBrain Buddy:</strong> Ensure you are running the latest version of BanterBrain Buddy to receive current API scope definitions.
            </li>
            <li>
                <strong>Check application status:</strong> Open the <a href=""https://dev.twitch.tv/console/apps"" target=""_blank"" rel=""noopener noreferrer"" style=""color: #bf94ff;"">Twitch Developer Console</a> and verify your application is active with no policy flags.
            </li>
            <li>
                <strong>Check log files:</strong> Inspect the log in <code>%APPDATA%\BanterBrain\logs</code> to see the exact scope list that was sent.
            </li>
            <li>
                <strong>Try again:</strong> Return to BanterBrain Buddy Settings and click <strong>Authorize to Twitch</strong> again.
            </li>";

            string actions = @"
            <a href=""https://dev.twitch.tv/console/apps"" target=""_blank"" rel=""noopener noreferrer"" class=""btn btn-primary"">
                Open Twitch Developer Console
            </a>";

            return new ErrorPresentation
            {
                PageTitle = "Invalid Permission Scope",
                BadgeText = "Scope Configuration Error",
                BadgeColor = "var(--warning-amber)",
                BadgeBg = "var(--warning-bg)",
                IconSvg = @"<svg width=""24"" height=""24"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2.5"" stroke-linecap=""round"" stroke-linejoin=""round""><polygon points=""12 2 2 7 12 12 22 7 12 2""></polygon><polyline points=""2 17 12 22 22 17""></polyline><polyline points=""2 12 12 17 22 12""></polyline></svg>",
                Heading = "Invalid Permission Scope Requested",
                Subtitle = "Twitch rejected one or more requested OAuth permission scopes.",
                BannerHtml = banner,
                MiddleCardHtml = "",
                StepsTitle = "Troubleshooting Scope Errors",
                StepsHtml = steps,
                ActionsHtml = actions
            };
        }

        private static ErrorPresentation BuildUnauthorizedClientPresentation(string encConfiguredUri, string encHttpsConfiguredUri)
        {
            string banner = @"
            <div class=""banner banner-danger"">
                <div class=""banner-title"">
                    <svg width=""18"" height=""18"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round""><polygon points=""12 2 2 7 12 12 22 7 12 2""></polygon><polyline points=""2 17 12 22 22 17""></polyline><polyline points=""2 12 12 17 22 12""></polyline></svg>
                    Client Grant Flow Not Authorized
                </div>
                <p>Twitch rejected this authorization request because the application is not authorized to use the Implicit grant flow (response_type=token) or client settings need updating.</p>
            </div>";

            string steps = $@"
            <li>
                <strong>Open Twitch Developer Applications:</strong> Go to <a href=""https://dev.twitch.tv/console/apps"" target=""_blank"" rel=""noopener noreferrer"" style=""color: #bf94ff;"">https://dev.twitch.tv/console/apps</a> and click <strong>Manage</strong> on your application.
            </li>
            <li>
                <strong>Verify Application Type:</strong> Ensure the application category is set to <code>Chat Bot</code> or <code>Application Integration</code>.
            </li>
            <li>
                <strong>Re-save settings:</strong> Ensure the OAuth Redirect URL is set to <code>{encConfiguredUri}</code> (if Twitch insists on HTTPS when adding it, save <code>{encHttpsConfiguredUri}</code> first, then edit it to remove the <code>s</code>), then click <strong>Save</strong> at the bottom of the page.
            </li>
            <li>
                <strong>Try again:</strong> Return to BanterBrain Buddy and click <strong>Authorize to Twitch</strong> again.
            </li>";

            string actions = @"
            <a href=""https://dev.twitch.tv/console/apps"" target=""_blank"" rel=""noopener noreferrer"" class=""btn btn-primary"">
                Open Twitch Developer Console
            </a>";

            return new ErrorPresentation
            {
                PageTitle = "Unauthorized Client Grant",
                BadgeText = "Client Not Authorized",
                BadgeColor = "var(--error-red)",
                BadgeBg = "var(--error-bg)",
                IconSvg = @"<svg width=""24"" height=""24"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2.5"" stroke-linecap=""round"" stroke-linejoin=""round""><polygon points=""12 2 2 7 12 12 22 7 12 2""></polygon><polyline points=""2 17 12 22 22 17""></polyline><polyline points=""2 12 12 17 22 12""></polyline></svg>",
                Heading = "Client Grant Flow Not Authorized",
                Subtitle = "Twitch rejected the authorization flow for this application.",
                BannerHtml = banner,
                MiddleCardHtml = "",
                StepsTitle = "How to Resolve Client Authorization",
                StepsHtml = steps,
                ActionsHtml = actions
            };
        }

        private static ErrorPresentation BuildUnsupportedResponseTypePresentation(string encConfiguredUri)
        {
            string banner = @"
            <div class=""banner banner-warning"">
                <div class=""banner-title"">
                    Unsupported Response Type
                </div>
                <p>Twitch does not support the requested response type for your application configuration.</p>
            </div>";

            string steps = $@"
            <li>
                <strong>Verify your Twitch Application:</strong> Open <a href=""https://dev.twitch.tv/console/apps"" target=""_blank"" rel=""noopener noreferrer"" style=""color: #bf94ff;"">https://dev.twitch.tv/console/apps</a> and verify your app settings.
            </li>
            <li>
                <strong>Check Redirect URL:</strong> Make sure <code>{encConfiguredUri}</code> is saved under OAuth Redirect URLs.
            </li>
            <li>
                <strong>Update BanterBrain Buddy:</strong> Ensure your application is up to date.
            </li>";

            string actions = @"
            <a href=""https://dev.twitch.tv/console/apps"" target=""_blank"" rel=""noopener noreferrer"" class=""btn btn-primary"">
                Open Twitch Developer Console
            </a>";

            return new ErrorPresentation
            {
                PageTitle = "Unsupported Response Type",
                BadgeText = "Response Type Error",
                BadgeColor = "var(--warning-amber)",
                BadgeBg = "var(--warning-bg)",
                IconSvg = @"<svg width=""24"" height=""24"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2.5"" stroke-linecap=""round"" stroke-linejoin=""round""><circle cx=""12"" cy=""12"" r=""10""></circle><line x1=""12"" y1=""8"" x2=""12"" y2=""12""></line><line x1=""12"" y1=""16"" x2=""12.01"" y2=""16""></line></svg>",
                Heading = "Unsupported OAuth Response Type",
                Subtitle = "Twitch rejected the response type requested by BanterBrain Buddy.",
                BannerHtml = banner,
                MiddleCardHtml = "",
                StepsTitle = "Troubleshooting Steps",
                StepsHtml = steps,
                ActionsHtml = actions
            };
        }

        private static ErrorPresentation BuildServerErrorPresentation(string normError)
        {
            string banner = @"
            <div class=""banner banner-danger"">
                <div class=""banner-title"">
                    <svg width=""18"" height=""18"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round""><path d=""M18 10h-1.26A8 8 0 1 0 9 20h9a5 5 0 0 0 0-10z""></path><line x1=""12"" y1=""12"" x2=""12"" y2=""15""></line><line x1=""12"" y1=""18"" x2=""12.01"" y2=""18""></line></svg>
                    Twitch Server Issue
                </div>
                <p>This is a temporary issue on Twitch's authentication infrastructure, not an error with your computer, network, or BanterBrain Buddy settings.</p>
            </div>";

            string steps = @"
            <li>
                <strong>Check Twitch Status:</strong> Visit <a href=""https://status.twitch.tv"" target=""_blank"" rel=""noopener noreferrer"" style=""color: #bf94ff;"">https://status.twitch.tv</a> to see if Twitch has reported an ongoing service interruption.
            </li>
            <li>
                <strong>Wait 1–2 minutes:</strong> Twitch's authentication services typically recover rapidly from temporary overload.
            </li>
            <li>
                <strong>Retry Authorization:</strong> Return to BanterBrain Buddy Settings and click <strong>Authorize to Twitch</strong> again.
            </li>";

            string actions = @"
            <a href=""https://status.twitch.tv"" target=""_blank"" rel=""noopener noreferrer"" class=""btn btn-primary"">
                <svg width=""16"" height=""16"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round""><path d=""M18 10h-1.26A8 8 0 1 0 9 20h9a5 5 0 0 0 0-10z""></path></svg>
                Check Twitch Status
            </a>";

            return new ErrorPresentation
            {
                PageTitle = "Twitch Server Error",
                BadgeText = "Twitch Service Issue",
                BadgeColor = "var(--error-red)",
                BadgeBg = "var(--error-bg)",
                IconSvg = @"<svg width=""24"" height=""24"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2.5"" stroke-linecap=""round"" stroke-linejoin=""round""><path d=""M18 10h-1.26A8 8 0 1 0 9 20h9a5 5 0 0 0 0-10z""></path><line x1=""12"" y1=""12"" x2=""12"" y2=""15""></line><line x1=""12"" y1=""18"" x2=""12.01"" y2=""18""></line></svg>",
                Heading = "Twitch Service Temporarily Unavailable",
                Subtitle = "Twitch's authentication servers reported an internal error or are currently overloaded.",
                BannerHtml = banner,
                MiddleCardHtml = "",
                StepsTitle = "What to Do",
                StepsHtml = steps,
                ActionsHtml = actions
            };
        }

        private static ErrorPresentation BuildMissingTokenPresentation()
        {
            string banner = @"
            <div class=""banner banner-warning"">
                <div class=""banner-title"">
                    <svg width=""18"" height=""18"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round""><circle cx=""12"" cy=""12"" r=""10""></circle><line x1=""12"" y1=""8"" x2=""12"" y2=""12""></line><line x1=""12"" y1=""16"" x2=""12.01"" y2=""16""></line></svg>
                    Callback Was Visited Directly or Re-used
                </div>
                <p>OAuth callbacks can only be consumed once. Refreshing an expired callback page or navigating to this URL manually will not authenticate your account.</p>
            </div>";

            string steps = @"
            <li>
                <strong>Close this tab:</strong> You can close this browser tab as this session has ended.
            </li>
            <li>
                <strong>Return to BanterBrain Buddy:</strong> Open <strong>Settings &rarr; Streaming settings &rarr; Twitch</strong>.
            </li>
            <li>
                <strong>Initiate fresh authorization:</strong> Click <strong>Authorize to Twitch</strong> to generate a new authorization session.
            </li>
            <li>
                <strong>Approve prompt:</strong> Follow the Twitch authorization prompt in your browser until it automatically redirects.
            </li>";

            string actions = @"
            <a href=""https://dev.twitch.tv/console/apps"" target=""_blank"" rel=""noopener noreferrer"" class=""btn btn-primary"">
                Open Twitch Developer Console
            </a>";

            return new ErrorPresentation
            {
                PageTitle = "No Token Received",
                BadgeText = "Missing Token",
                BadgeColor = "var(--warning-amber)",
                BadgeBg = "var(--warning-bg)",
                IconSvg = @"<svg width=""24"" height=""24"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2.5"" stroke-linecap=""round"" stroke-linejoin=""round""><circle cx=""12"" cy=""12"" r=""10""></circle><line x1=""12"" y1=""8"" x2=""12"" y2=""12""></line><line x1=""12"" y1=""16"" x2=""12.01"" y2=""16""></line></svg>",
                Heading = "No Authorization Token Received",
                Subtitle = "The local webserver received a callback request without an access token or authorization code.",
                BannerHtml = banner,
                MiddleCardHtml = "",
                StepsTitle = "How to Re-authenticate",
                StepsHtml = steps,
                ActionsHtml = actions
            };
        }

        private static ErrorPresentation BuildGenericErrorPresentation(string encError, string encDescription, string encConfiguredUri, string encHttpsConfiguredUri)
        {
            string steps = $@"
            <li>
                <strong>Check error code:</strong> Note the error code <code>{encError}</code> and description above.
            </li>
            <li>
                <strong>Verify Client ID:</strong> Ensure your <strong>Twitch App Client ID</strong> in BanterBrain Buddy Settings matches your app in the <a href=""https://dev.twitch.tv/console/apps"" target=""_blank"" rel=""noopener noreferrer"" style=""color: #bf94ff;"">Twitch Developer Console</a>.
            </li>
            <li>
                <strong>Verify Redirect URL:</strong> Ensure <code>{encConfiguredUri}</code> is registered under OAuth Redirect URLs in the Twitch console. <em>(If Twitch requires <code>https://</code> when adding it, save <code>{encHttpsConfiguredUri}</code> first, then edit it to remove the <code>s</code> and save again.)</em>
            </li>
            <li>
                <strong>Retry:</strong> Return to BanterBrain Buddy Settings and click <strong>Authorize to Twitch</strong> again.
            </li>";

            string actions = @"
            <a href=""https://dev.twitch.tv/console/apps"" target=""_blank"" rel=""noopener noreferrer"" class=""btn btn-primary"">
                Open Twitch Developer Console
            </a>";

            return new ErrorPresentation
            {
                PageTitle = "Twitch Authorization Error",
                BadgeText = $"Error: {encError}",
                BadgeColor = "var(--error-red)",
                BadgeBg = "var(--error-bg)",
                IconSvg = @"<svg width=""24"" height=""24"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2.5"" stroke-linecap=""round"" stroke-linejoin=""round""><circle cx=""12"" cy=""12"" r=""10""></circle><line x1=""12"" y1=""8"" x2=""12"" y2=""12""></line><line x1=""12"" y1=""16"" x2=""12.01"" y2=""16""></line></svg>",
                Heading = "Twitch Authorization Error",
                Subtitle = encDescription,
                BannerHtml = "",
                MiddleCardHtml = "",
                StepsTitle = "Troubleshooting Steps",
                StepsHtml = steps,
                ActionsHtml = actions
            };
        }
    }
}
