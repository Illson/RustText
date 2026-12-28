using System.Net;
using System.Runtime.ExceptionServices;
using System.Security.Authentication;
using System.Security.Cryptography;

namespace RustText.Demo.Platform;

public static partial class UpdateService
{
    private const string MirrorPrefix = "https://updates.keep2space.ru/rusttext/";
    private const string MirrorKeyFingerprint = "04D5DD6314F42044E3210499460D818D9E97D592281F72D1BA2F73A64D61A772";
    private const string MirrorKey = """
        -----BEGIN PUBLIC KEY-----
        MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEArXI6JXpWvd+jtKAeAl8f
        sLB0WGy/ycQD+tB9FJnwp7xalxE5uF0zOecHZ/F6LO13xSyec0QqYRETmerW0rJT
        aemvjqIS8BMSATTNYBEEwdJv/HF9KmsIccqVEZUo+OC6afKw5AWEGI1oNLMFzuM9
        XlOuaKc8AxpVOBTDLOzFlEWgYB13e/eCobC5OwrvmzGcJkiEIaMFq2cv2pF5YYFp
        WGMUcKzBl1MQWDdkDLdnuzHCY/zWbGGoyCpkvS4+WV2oxOPZ4WJWs1ALTrb+U04l
        fmV2Y1mvah6i8jKovXq/dfslJc/OYKT1QWPfYExjsO/9fNnGJRcxX7RU2FBEMBTx
        tiWK/u6Ydp2iA78zXwc/ALyLQwiyA7k1sru56ADOv3PfLmBBlJ5RT2xHebAdGjTP
        F6EQ2Pko6DNNPvpFNf4OL4VsfjfXV5BQ/DA5RiqBNeCwVzwNHWOTUB32bu6Yk0xM
        wygKwIqz5Z1GC6yj1kIZU85ZQfjCMVdwfpqJnf1gwvuVAgMBAAE=
        -----END PUBLIC KEY-----
        """;

    private static HttpClient CreateMirrorClient(TimeSpan timeout) => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        UseCookies = false
    }) { Timeout = timeout };

    private static async Task<UpdateCheckResult> CheckWithMirrorAsync(
        string currentVersion, HttpClient github, bool updatesOnly, CancellationToken token, Func<bool>? useMirror = null)
    {
        using var mirror = CreateMirrorClient(TimeSpan.FromSeconds(20));
        return await CheckWithMirrorAsync(currentVersion, github, mirror, updatesOnly, token, useMirror).ConfigureAwait(false);
    }

    internal static async Task<UpdateCheckResult> CheckWithMirrorAsync(string currentVersion, HttpClient github,
        HttpClient mirror, bool updatesOnly, CancellationToken token, Func<bool>? useMirror = null)
    {
        try
        {
            return await WithDeadlineAsync(github, token, deadline =>
                CheckVersionCoreAsync(currentVersion, github, updatesOnly, deadline)).ConfigureAwait(false);
        }
        catch (Exception error) when (!token.IsCancellationRequested && CanUseMirror(error) && useMirror?.Invoke() != false)
        {
            try
            {
                return await WithDeadlineAsync(mirror, token, deadline =>
                    CheckVersionCoreAsync(currentVersion, mirror, updatesOnly, deadline, mirror: true, useMirror)).ConfigureAwait(false);
            }
            catch (Exception mirrorError) when (!token.IsCancellationRequested && MirrorUnavailable(mirrorError))
            {
                error.Data["UpdateMirrorError"] = mirrorError.Message;
                ExceptionDispatchInfo.Throw(error);
                throw;
            }
        }
    }

    internal static async Task<StagedUpdate> StageWithMirrorAsync(UpdateRelease release, string currentExecutable,
        HttpClient github, HttpClient mirror, CancellationToken token, Func<bool>? useMirror = null)
    {
        if (release.FromMirror)
            return await StageFromMirrorAsync(release).ConfigureAwait(false);

        try
        {
            return await StageAsync(release, currentExecutable, github, token).ConfigureAwait(false);
        }
        catch (Exception error) when (!token.IsCancellationRequested && release.ApiSha256 is not null && CanUseMirror(error)
            && useMirror?.Invoke() != false)
        {
            var archive = new Uri($"{MirrorPrefix}{release.TagName}/{ArchiveName}");
            var mirrored = release with
            {
                FromMirror = true,
                ArchiveUri = archive,
                ChecksumUri = release.ChecksumUri is null ? null : new Uri(archive.AbsoluteUri + ".sha256")
            };
            try
            {
                return await StageFromMirrorAsync(mirrored).ConfigureAwait(false);
            }
            catch (Exception mirrorError) when (!token.IsCancellationRequested && MirrorUnavailable(mirrorError))
            {
                error.Data["UpdateMirrorError"] = mirrorError.Message;
                ExceptionDispatchInfo.Throw(error);
                throw;
            }
        }

        Task<StagedUpdate> StageFromMirrorAsync(UpdateRelease update) =>
            WithDeadlineAsync(mirror, token, deadline => StageCoreAsync(update, currentExecutable, mirror, deadline, useMirror));
    }

    private static void EnsureMirrorEnabled(Func<bool>? useMirror)
    {
        if (useMirror?.Invoke() == false) throw new InvalidOperationException(Ui.Text("Зеркало обновлений отключено."));
    }

    private static bool CanUseMirror(Exception error) => error switch
    {
        TimeoutException or AuthenticationException or TaskCanceledException { InnerException: TimeoutException } => true,
        HttpRequestException request => request.StatusCode is null or HttpStatusCode.Forbidden
            or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            || ((int?)request.StatusCode is >= 500 and <= 599),
        HttpIOException => true,
        _ => false
    };

    private static bool MirrorUnavailable(Exception error) => error is HttpRequestException || CanUseMirror(error);

    private static async Task<byte[]> ReadSignedManifestAsync(HttpClient client, CancellationToken token, Func<bool>? useMirror)
    {
        EnsureMirrorEnabled(useMirror);
        var bytes = await GetLimitedBytesAsync(client, new Uri(MirrorPrefix + "latest.json"), MaximumReleaseJsonBytes, token)
            .ConfigureAwait(false);
        EnsureMirrorEnabled(useMirror);
        var signature = await GetLimitedBytesAsync(client, new Uri(MirrorPrefix + "latest.json.sig"), 384, token)
            .ConfigureAwait(false);
        EnsureMirrorEnabled(useMirror);
        if (!VerifyMirrorSignature(bytes, signature, MirrorKey, MirrorKeyFingerprint))
            throw new InvalidDataException("The update mirror manifest signature is invalid.");
        return bytes;
    }

    internal static bool VerifyMirrorSignature(byte[] manifest, byte[] signature, string pem, string fingerprint)
    {
        if (signature.Length != 384) return false;
        using var rsa = RSA.Create();
        rsa.ImportFromPem(pem);
        return rsa.KeySize == 3072 &&
            Convert.ToHexString(SHA256.HashData(rsa.ExportSubjectPublicKeyInfo())).Equals(fingerprint, StringComparison.Ordinal) &&
            rsa.VerifyData(manifest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
    }

    private static async Task<HttpResponseMessage> SendMirrorRequestAsync(HttpClient client, Uri uri,
        long maximumBytes, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            var status = response.StatusCode;
            response.Dispose();
            throw new HttpRequestException($"The update mirror returned HTTP {(int)status}.", null, status);
        }
        if (response.Content.Headers.ContentLength is long length && length > maximumBytes)
        {
            response.Dispose();
            throw new InvalidDataException("The update mirror response exceeds its declared size limit.");
        }
        return response;
    }
}
