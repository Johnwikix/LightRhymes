using System.Net;

namespace Lyricify.Lyrics.Providers.Web
{
    public static class Proxy
    {
        /// <summary>
        /// 设置代理
        /// </summary>
        /// <param name="host"></param>
        /// <param name="port"></param>
        /// <param name="username"></param>
        /// <param name="password"></param>
        public static void SetProxy(string host, int port, string? username, string? password)
        {
            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(15),
                Proxy = new WebProxy(host, port)
            };
            if (!string.IsNullOrEmpty(username))
                handler.Proxy.Credentials = new NetworkCredential(username, password);

            Interlocked.Exchange(ref BaseApi.HttpClient, BaseApi.CreateClient(handler));
        }

        /// <summary>
        /// 禁用代理，不使用系统代理
        /// </summary>
        public static void DisableProxy()
        {
            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(15),
                Proxy = null,
                UseProxy = false
            };
            Interlocked.Exchange(ref BaseApi.HttpClient, BaseApi.CreateClient(handler));
        }

        /// <summary>
        /// 清除代理设定
        /// </summary>
        public static void ClearProxy()
        {
            Interlocked.Exchange(ref BaseApi.HttpClient, BaseApi.CreateClient());
        }
    }
}
