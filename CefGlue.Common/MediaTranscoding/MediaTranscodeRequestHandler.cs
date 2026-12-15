#nullable enable
namespace Xilium.CefGlue.Common.MediaTranscoding
{
    internal sealed class MediaTranscodeResourceRequestHandler(CefResourceHandler resourceHandler) : CefResourceRequestHandler
    {
        protected override CefCookieAccessFilter? GetCookieAccessFilter(CefBrowser browser, CefFrame frame, CefRequest request) => null;
        protected override CefResourceHandler GetResourceHandler(CefBrowser browser, CefFrame frame, CefRequest request) => resourceHandler;
    }

    internal sealed class MediaTranscodeDelegatingRequestHandler(ICefBrowserHost owner, MediaTranscodeService media) : CefRequestHandler
    {
        protected override CefResourceRequestHandler? GetResourceRequestHandler(
            CefBrowser browser, CefFrame frame, CefRequest request, bool isNavigation, bool isDownload, string requestInitiator, ref bool disableDefaultHandling)
        {
            if (media.TryCreateHandler(request) is { } handler) return new MediaTranscodeResourceRequestHandler(handler);
            return owner.RequestHandler?.HandleGetResourceRequestHandler(browser, frame, request, isNavigation, isDownload, requestInitiator, ref disableDefaultHandling);
        }

        protected override bool OnBeforeBrowse(CefBrowser browser, CefFrame frame, CefRequest request, bool userGesture, bool isRedirect)
            => owner.RequestHandler?.HandleOnBeforeBrowse(browser, frame, request, userGesture, isRedirect) ?? base.OnBeforeBrowse(browser, frame, request, userGesture, isRedirect);

        protected override bool OnOpenUrlFromTab(CefBrowser browser, CefFrame frame, string targetUrl, CefWindowOpenDisposition targetDisposition, bool userGesture)
            => owner.RequestHandler?.HandleOnOpenUrlFromTab(browser, frame, targetUrl, targetDisposition, userGesture) ?? base.OnOpenUrlFromTab(browser, frame, targetUrl, targetDisposition, userGesture);

        protected override bool GetAuthCredentials(CefBrowser browser, string originUrl, bool isProxy, string host, int port, string realm, string scheme, CefAuthCallback callback)
            => owner.RequestHandler?.HandleGetAuthCredentials(browser, originUrl, isProxy, host, port, realm, scheme, callback) ?? base.GetAuthCredentials(browser, originUrl, isProxy, host, port, realm, scheme, callback);

        protected override bool OnCertificateError(CefBrowser browser, CefErrorCode certError, string requestUrl, CefSslInfo sslInfo, CefCallback callback)
            => owner.RequestHandler?.HandleOnCertificateError(browser, certError, requestUrl, sslInfo, callback) ?? base.OnCertificateError(browser, certError, requestUrl, sslInfo, callback);

        protected override bool OnSelectClientCertificate(CefBrowser browser, bool isProxy, string host, int port, CefX509Certificate[] certificates, CefSelectClientCertificateCallback callback)
            => owner.RequestHandler?.HandleOnSelectClientCertificate(browser, isProxy, host, port, certificates, callback) ?? base.OnSelectClientCertificate(browser, isProxy, host, port, certificates, callback);

        protected override void OnRenderViewReady(CefBrowser browser)
        {
            if (owner.RequestHandler != null) owner.RequestHandler.HandleOnRenderViewReady(browser);
            else base.OnRenderViewReady(browser);
        }

        protected override void OnRenderProcessTerminated(CefBrowser browser, CefTerminationStatus status, int error_code, string error)
        {
            if (!browser.IsPopup) media.ResetDocument();
            if (owner.RequestHandler != null) owner.RequestHandler.HandleOnRenderProcessTerminated(browser, status, error_code, error);
            else base.OnRenderProcessTerminated(browser, status, error_code, error);
        }

        protected override bool OnRenderProcessUnresponsive(CefBrowser browser, CefUnresponsiveProcessCallback callback)
            => owner.RequestHandler?.HandleOnRenderProcessUnresponsive(browser, callback) ?? base.OnRenderProcessUnresponsive(browser, callback);

        protected override void OnRenderProcessResponsive(CefBrowser browser)
        {
            if (owner.RequestHandler != null) owner.RequestHandler.HandleOnRenderProcessResponsive(browser);
            else base.OnRenderProcessResponsive(browser);
        }

        protected override void OnDocumentAvailableInMainFrame(CefBrowser browser)
        {
            if (owner.RequestHandler != null) owner.RequestHandler.HandleOnDocumentAvailableInMainFrame(browser);
            else base.OnDocumentAvailableInMainFrame(browser);
        }
    }
}
