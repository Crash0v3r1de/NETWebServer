using NETWebServer.Bench.Common;
using NETWebServer.Configuration;

namespace NETWebServer.Bench.Runner.Subjects;

/// <summary>
/// nginx with the same limits and answers, as an outside reference. It always sends a Server
/// header, which the others do not.
/// </summary>
internal static class NginxConfig
{
    public static string Write(string work, SubjectSettings s)
    {
        string content = Path.Combine(work, "nginx-content");
        Directory.CreateDirectory(content);
        Directory.CreateDirectory(Path.Combine(work, "logs"));
        Directory.CreateDirectory(Path.Combine(work, "temp"));
        foreach (string name in new[] { "1k", "100k", "10m" })
        {
            File.WriteAllBytes(Path.Combine(content, name), Endpoints.Find("/" + name)!);
        }

        string workers = s.Processors == 0 ? "auto" : $"{s.Processors}";
        string root = ConfigValue.Quote(content.Replace('\\', '/'));
        return $$"""
            daemon off;
            worker_processes {{workers}};
            error_log stderr warn;
            pid logs/nginx-bench.pid;
            events { worker_connections {{s.ConnectionsMax}}; }
            http {
                access_log off;
                server_tokens off;
                default_type {{Endpoints.ContentType}};
                sendfile on;
                tcp_nopush on;
                etag off;
                max_ranges 0;
                keepalive_requests 1000000000;
                keepalive_timeout {{(long)s.KeepAliveTimeout.TotalSeconds}}s;
                client_header_timeout {{(long)s.HeaderTimeout.TotalSeconds}}s;
                client_header_buffer_size 1k;
                large_client_header_buffers 4 {{s.RequestHeaderMax / 4}};
                client_max_body_size {{s.BodyMax}};
                client_body_temp_path temp/body;
                proxy_temp_path temp/proxy;
                fastcgi_temp_path temp/fastcgi;
                uwsgi_temp_path temp/uwsgi;
                scgi_temp_path temp/scgi;
                server {
                    listen {{s.Listen}} backlog={{s.Backlog}};
                    root {{root}};
                    add_header Last-Modified "";
                    location = / { return 200 "Hello, World!"; }
                    location = /1k { }
                    location = /100k { }
                    location = /10m { }
                    location / { return 404; }
                }
            }

            """;
    }
}
