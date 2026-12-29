using System.Runtime.InteropServices;
using System.Text;

namespace Void.EXStremio.Web.Providers.Media.Alloha {
    // libcurl-impersonate (BoringSSL + curl-impersonate fingerprints) via P/Invoke - the gate on
    // the alloha edge fleet rejects .NET Schannel ClientHellos, so the whole alloha chain runs
    // through this native client with the chrome131 fingerprint. one handle per request: no
    // leftover POST state between calls.
    static class CurlImpersonateClient {
        const string Dll = "libcurl-impersonate.dll";

        const int CURLOPT_URL = 10002;
        const int CURLOPT_WRITEFUNCTION = 20011;
        const int CURLOPT_WRITEDATA = 10001;
        const int CURLOPT_HTTPHEADER = 10023;
        const int CURLOPT_POSTFIELDS = 10015;
        const int CURLOPT_POSTFIELDSIZE = 60;
        const int CURLOPT_POST = 47;
        const int CURLOPT_TIMEOUT = 13;
        const int CURLOPT_FOLLOWLOCATION = 52;
        const int CURLOPT_ACCEPT_ENCODING = 10102;
        const int CURLOPT_HTTP_VERSION = 95;
        const int CURL_HTTP_VERSION_1_1 = 1;
        const int CURLINFO_RESPONSE_CODE = 0x200002;

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr curl_easy_init();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int curl_easy_impersonate(IntPtr curl, string target, int defaultHeaders);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int curl_easy_setopt(IntPtr curl, int option, IntPtr param);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int curl_easy_setopt(IntPtr curl, int option, int param);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int curl_easy_setopt(IntPtr curl, int option, WriteCb cb);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int curl_easy_perform(IntPtr curl);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int curl_easy_cleanup(IntPtr curl);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr curl_slist_append(IntPtr list, string header);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern void curl_slist_free_all(IntPtr list);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int curl_easy_getinfo(IntPtr curl, int info, out long val);

        delegate nuint WriteCb(IntPtr ptr, nuint size, nuint nmemb, IntPtr userdata);

        static readonly WriteCb WriteOne = (ptr, size, nmemb, ud) => {
            var n = checked((int)(size * nmemb));
            var bytes = new byte[n];
            Marshal.Copy(ptr, bytes, 0, n);
            ((MemoryStream)GCHandle.FromIntPtr(ud).Target!).Write(bytes, 0, n);
            return size * nmemb;
        };

        public static (int Status, byte[] Body) Request(string url, IReadOnlyDictionary<string, string> headers, string? post = null, int timeoutSeconds = 40) {
            var curl = curl_easy_init();
            if (curl == IntPtr.Zero) { throw new HttpRequestException("Alloha: curl_easy_init failed"); }
            try {
                if (curl_easy_impersonate(curl, "chrome131", 1) != 0) { throw new HttpRequestException("Alloha: curl_easy_impersonate failed"); }
                var ms = new MemoryStream();
                var handle = GCHandle.Alloc(ms);
                IntPtr slist = IntPtr.Zero;
                IntPtr urlPtr = Marshal.StringToHGlobalAnsi(url);
                IntPtr encPtr = Marshal.StringToHGlobalAnsi("gzip, deflate, br, zstd");
                try {
                    curl_easy_setopt(curl, CURLOPT_URL, urlPtr);
                    curl_easy_setopt(curl, CURLOPT_WRITEFUNCTION, WriteOne);
                    curl_easy_setopt(curl, CURLOPT_WRITEDATA, GCHandle.ToIntPtr(handle));
                    curl_easy_setopt(curl, CURLOPT_FOLLOWLOCATION, 1);
                    curl_easy_setopt(curl, CURLOPT_HTTP_VERSION, CURL_HTTP_VERSION_1_1);
                    curl_easy_setopt(curl, CURLOPT_ACCEPT_ENCODING, encPtr);
                    curl_easy_setopt(curl, CURLOPT_TIMEOUT, timeoutSeconds);
                    foreach (var (k, v) in headers) { slist = curl_slist_append(slist, $"{k}: {v}"); }
                    if (slist != IntPtr.Zero) { curl_easy_setopt(curl, CURLOPT_HTTPHEADER, slist); }
                    if (post != null) {
                        var bytes = Encoding.UTF8.GetBytes(post);
                        var p = Marshal.AllocHGlobal(bytes.Length);
                        Marshal.Copy(bytes, 0, p, bytes.Length);
                        curl_easy_setopt(curl, CURLOPT_POSTFIELDS, p);
                        curl_easy_setopt(curl, CURLOPT_POSTFIELDSIZE, bytes.Length);
                        curl_easy_setopt(curl, CURLOPT_POST, 1);
                        Marshal.FreeHGlobal(p);
                    }
                    var rc = curl_easy_perform(curl);
                    if (rc != 0) { throw new HttpRequestException($"Alloha: curl_easy_perform failed: {rc}"); }
                    curl_easy_getinfo(curl, CURLINFO_RESPONSE_CODE, out long code);
                    return ((int)code, ms.ToArray());
                } finally {
                    handle.Free();
                    if (slist != IntPtr.Zero) { curl_slist_free_all(slist); }
                    Marshal.FreeHGlobal(urlPtr);
                    Marshal.FreeHGlobal(encPtr);
                }
            } finally {
                curl_easy_cleanup(curl);
            }
        }
    }
}