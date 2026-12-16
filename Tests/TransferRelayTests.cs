using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

public sealed class TransferRelayTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task RelayRequiresAuthenticationRestrictsHostsAndReportsTheGoogleResult(bool accepted, bool redirect)
    {
        const string endpoint = "/api/v1/files/relay";
        const string token = "relay-test";
        const string source = "https://downloader.disk.yandex.ru/resource/file";
        const string storage = "https://mds.storage.yandex.net/resource/file";
        const string destination = "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id=test-session";
        byte[] bytes = [1, 2, 3];
        var requests = new List<HttpMethod>();
        var stored = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var directory = Directory.CreateTempSubdirectory("oblakohub-relay-");

        try
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "credentials.json"),
                JsonSerializer.Serialize(new { TokenHash = hash }));

            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("OBLAKO_DATA", directory.FullName);
                builder.ConfigureServices(services => services.AddHttpClient("provider-transfer")
                    .ConfigurePrimaryHttpMessageHandler(() => new Endpoint(async (request, ct) =>
                    {
                        Assert.Null(request.Headers.Authorization);
                        requests.Add(request.Method);
                        if (request.Method == HttpMethod.Get)
                        {
                            if (redirect && request.RequestUri!.AbsoluteUri == source)
                            {
                                var response = new HttpResponseMessage(HttpStatusCode.Found);
                                response.Headers.Location = new Uri(storage);
                                return response;
                            }

                            Assert.Equal(redirect ? storage : source, request.RequestUri!.AbsoluteUri);
                            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
                        }

                        Assert.Equal(HttpMethod.Put, request.Method);
                        Assert.Equal(destination, request.RequestUri!.AbsoluteUri);
                        Assert.Equal(bytes.Length, request.Content!.Headers.ContentLength);
                        stored.TrySetResult(await request.Content.ReadAsByteArrayAsync(ct));
                        return new HttpResponseMessage(accepted ? HttpStatusCode.OK : HttpStatusCode.BadRequest)
                        {
                            Content = JsonContent.Create(new { id = "google-file" })
                        };
                    })));
            });
            using var client = factory.CreateClient();
            var job = new { source, destination, size = bytes.Length };
            using var denied = await client.PostAsJsonAsync(endpoint, job);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var invalid = await client.PostAsJsonAsync(endpoint,
                new { source = "https://127.0.0.1/test", destination, size = bytes.Length });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Empty(requests);

            using var start = await client.PostAsJsonAsync(endpoint, job);
            Assert.Equal(HttpStatusCode.Accepted, start.StatusCode);
            var id = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            Assert.Equal(bytes, await stored.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            string? state;
            string? error;
            do
            {
                var response = await client.GetFromJsonAsync<JsonElement>($"{endpoint}/{id}", timeout.Token);
                state = response.GetProperty("state").GetString();
                error = response.GetProperty("error").GetString();
                if (state == "running")
                    await Task.Delay(20, timeout.Token);
            } while (state == "running");

            Assert.Equal(accepted ? "completed" : "failed", state);
            Assert.Equal(accepted ? null : "Google Drive не завершил загрузку (HTTP 400).", error);
            var expectedRequests = redirect
                ? new[] { HttpMethod.Get, HttpMethod.Get, HttpMethod.Put }
                : new[] { HttpMethod.Get, HttpMethod.Put };
            Assert.Equal(expectedRequests, requests);
            Assert.Empty(Directory.GetFiles(Path.Combine(directory.FullName, "files")));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("local", null)]
    [InlineData("local", 2L)]
    [InlineData("yandex", null)]
    [InlineData("google", null)]
    [InlineData("mail", null)]
    public async Task RelayCopiesBetweenTheOwnCloudAndExternalProviders(string target, long? quota)
    {
        const string endpoint = "/api/v1/files/relay";
        const string token = "relay-test";
        const string download = "https://downloader.disk.yandex.ru/resource/file";
        const string google = "https://www.googleapis.com/upload/drive/v3/files?upload_id=test-session";
        const string yandex = "https://uploader1d.dst.yandex.net/upload-target/example";
        byte[] bytes = [1, 2, 3];
        byte[]? sent = null;
        var directory = Directory.CreateTempSubdirectory("oblakohub-relay-");

        try
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "credentials.json"),
                JsonSerializer.Serialize(new { TokenHash = hash, QuotaBytes = quota }));
            var files = Directory.CreateDirectory(Path.Combine(directory.FullName, "files"));
            if (target != "local")
                await File.WriteAllBytesAsync(Path.Combine(files.FullName, "source.txt"), bytes);

            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("OBLAKO_DATA", directory.FullName);
                builder.ConfigureServices(services => services.AddHttpClient("provider-transfer")
                    .ConfigurePrimaryHttpMessageHandler(() => new Endpoint(async (request, ct) =>
                    {
                        if (target == "local")
                        {
                            Assert.Equal(HttpMethod.Get, request.Method);
                            Assert.Equal(download, request.RequestUri!.AbsoluteUri);
                            Assert.Null(request.Headers.Authorization);
                            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
                        }

                        Assert.Equal(HttpMethod.Put, request.Method);
                        var expected = target switch
                        {
                            "google" => google,
                            "yandex" => yandex,
                            _ => "https://webdav.cloud.mail.ru/Folder%20One/report.txt"
                        };
                        Assert.Equal(expected, request.RequestUri!.AbsoluteUri);
                        if (target == "mail")
                        {
                            Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
                            Assert.Equal("mail@example.test:test-password",
                                Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
                            Assert.Equal("*", Assert.Single(request.Headers.IfNoneMatch).Tag);
                        }
                        else
                            Assert.Null(request.Headers.Authorization);

                        sent = await request.Content!.ReadAsByteArrayAsync(ct);
                        return new HttpResponseMessage(HttpStatusCode.Created)
                        {
                            Content = JsonContent.Create(new { id = "uploaded-file" })
                        };
                    })));
            });
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var job = new
            {
                source = target == "local" ? download : null,
                localSource = target == "local" ? null : "source.txt",
                localDestination = target == "local" ? "destination.txt" : null,
                destination = target == "google" ? google : target == "yandex" ? yandex : null,
                mail = target == "mail" ? new { email = "mail@example.test", password = "test-password", path = "Folder One/report.txt" } : null,
                size = bytes.Length
            };
            using var start = await client.PostAsJsonAsync(endpoint, job);
            Assert.Equal(HttpStatusCode.Accepted, start.StatusCode);
            var id = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            JsonElement state;
            do
            {
                state = await client.GetFromJsonAsync<JsonElement>($"{endpoint}/{id}", timeout.Token);
                if (state.GetProperty("state").GetString() != "running")
                    break;
                await Task.Delay(20, timeout.Token);
            } while (true);

            Assert.Equal(quota is null ? "completed" : "failed", state.GetProperty("state").GetString());
            if (target != "local")
            {
                Assert.Equal(bytes, sent);
                Assert.True(File.Exists(Path.Combine(files.FullName, "source.txt")));
            }
            else if (quota is null)
                Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(files.FullName, "destination.txt")));
            else
                Assert.Empty(files.GetFiles());

            Assert.Empty(directory.GetFiles("*.upload"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class Endpoint(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
