using System.Collections.Concurrent;
using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using ContentDispositionHeaderValueIdentityExtensions = Microsoft.Net.Http.Headers.ContentDispositionHeaderValueIdentityExtensions;
using HeaderUtilities = Microsoft.Net.Http.Headers.HeaderUtilities;
using MediaTypeHeaderValue = Microsoft.Net.Http.Headers.MediaTypeHeaderValue;

var builder = WebApplication.CreateBuilder(args);

var registryUrl = Environment.GetEnvironmentVariable("REGISTRY_URL") ?? "http://registry:5000";
if (!Uri.TryCreate(registryUrl, UriKind.Absolute, out var registryBaseUri)
    || (registryBaseUri.Scheme != Uri.UriSchemeHttp && registryBaseUri.Scheme != Uri.UriSchemeHttps)
    || registryBaseUri.UserInfo.Length != 0
    || registryBaseUri.Query.Length != 0
    || registryBaseUri.Fragment.Length != 0
    || registryBaseUri.AbsolutePath != "/")
    throw new InvalidOperationException(
        "REGISTRY_URL must be an absolute http(s) URL with a host and optional port, without userinfo, path, query or fragment");
var registryAuthority = registryBaseUri.Authority;
registryUrl = registryBaseUri.GetLeftPart(UriPartial.Authority); // канонический URL без завершающего слэша
var registryUser = Environment.GetEnvironmentVariable("REGISTRY_USER") ?? "";
var registryPassword = Environment.GetEnvironmentVariable("REGISTRY_PASSWORD") ?? "";
var appPassword = Environment.GetEnvironmentVariable("APP_PASSWORD") ?? "";
var enableDelete = (Environment.GetEnvironmentVariable("ENABLE_DELETE") ?? "false").Equals("true", StringComparison.OrdinalIgnoreCase);
var registryTlsVerify = (Environment.GetEnvironmentVariable("REGISTRY_TLS_VERIFY") ?? "false").Equals("true", StringComparison.OrdinalIgnoreCase);
var maxUploadSetting = Environment.GetEnvironmentVariable("MAX_UPLOAD_GB");
var maxUploadGb = 5d;
if (!string.IsNullOrWhiteSpace(maxUploadSetting)
    && !double.TryParse(maxUploadSetting, NumberStyles.Float, CultureInfo.InvariantCulture, out maxUploadGb))
    throw new InvalidOperationException("MAX_UPLOAD_GB must be a positive number with '.' as the decimal separator");
var maxUploadBytesValue = maxUploadGb * 1024 * 1024 * 1024;
if (!double.IsFinite(maxUploadBytesValue) || maxUploadBytesValue <= 0 || maxUploadBytesValue > long.MaxValue - 1024d * 1024)
    throw new InvalidOperationException("MAX_UPLOAD_GB must be positive, finite and within the supported request-size range");
var maxUploadBytes = (long)maxUploadBytesValue;
var maxExpandedSetting = Environment.GetEnvironmentVariable("MAX_EXPANDED_UPLOAD_GB");
var maxExpandedGb = maxUploadBytes > long.MaxValue / 4
    ? (long.MaxValue - 1024d * 1024) / (1024d * 1024 * 1024)
    : maxUploadGb * 4;
if (!string.IsNullOrWhiteSpace(maxExpandedSetting)
    && !double.TryParse(maxExpandedSetting, NumberStyles.Float, CultureInfo.InvariantCulture, out maxExpandedGb))
    throw new InvalidOperationException("MAX_EXPANDED_UPLOAD_GB must be a positive number with '.' as the decimal separator");
var maxExpandedBytesValue = maxExpandedGb * 1024 * 1024 * 1024;
if (!double.IsFinite(maxExpandedBytesValue) || maxExpandedBytesValue <= 0 || maxExpandedBytesValue > long.MaxValue - 1024d * 1024)
    throw new InvalidOperationException("MAX_EXPANDED_UPLOAD_GB must be positive, finite and within the supported archive-size range");
var maxExpandedBytes = (long)maxExpandedBytesValue;
const long maxManifestBytes = 16 * 1024 * 1024;
var uploadTimeoutSetting = Environment.GetEnvironmentVariable("UPLOAD_TIMEOUT_SECONDS");
var uploadTimeoutSeconds = 7200;
if (!string.IsNullOrWhiteSpace(uploadTimeoutSetting)
    && !int.TryParse(uploadTimeoutSetting, NumberStyles.Integer, CultureInfo.InvariantCulture, out uploadTimeoutSeconds))
    throw new InvalidOperationException("UPLOAD_TIMEOUT_SECONDS must be an integer between 1 and 86400");
if (uploadTimeoutSeconds <= 0 || uploadTimeoutSeconds > 86400)
    throw new InvalidOperationException("UPLOAD_TIMEOUT_SECONDS must be an integer between 1 and 86400");
var uploadTimeout = TimeSpan.FromSeconds(uploadTimeoutSeconds);
var maxUploadTagsSetting = Environment.GetEnvironmentVariable("MAX_UPLOAD_TAGS");
var maxUploadTags = 20;
if (!string.IsNullOrWhiteSpace(maxUploadTagsSetting)
    && !int.TryParse(maxUploadTagsSetting, NumberStyles.Integer, CultureInfo.InvariantCulture, out maxUploadTags))
    throw new InvalidOperationException("MAX_UPLOAD_TAGS must be an integer between 1 and 1000");
if (maxUploadTags <= 0 || maxUploadTags > 1000)
    throw new InvalidOperationException("MAX_UPLOAD_TAGS must be an integer between 1 and 1000");
var uploadTmpDir = Path.GetFullPath(Environment.GetEnvironmentVariable("UPLOAD_TMPDIR") ?? Path.GetTempPath());
try { Directory.CreateDirectory(uploadTmpDir); }
catch (Exception ex) { throw new InvalidOperationException($"UPLOAD_TMPDIR '{uploadTmpDir}' cannot be created or is not writable", ex); }
var skopeoPath = Environment.GetEnvironmentVariable("SKOPEO_PATH") ?? "skopeo";
// Публичный host виден клиентам в UI и docker pull; по умолчанию совпадает с upstream authority.
// Он никогда не используется для HTTP-запросов и authfile — только для отображения.
var registryPublicHostSetting = (Environment.GetEnvironmentVariable("REGISTRY_PUBLIC_HOST") ?? "").Trim();
var registryPublicHost = registryAuthority;
if (registryPublicHostSetting.Length > 0)
{
    if (!Uri.TryCreate("http://" + registryPublicHostSetting + "/", UriKind.Absolute, out var publicUri)
        || publicUri.UserInfo.Length != 0
        || publicUri.Query.Length != 0
        || publicUri.Fragment.Length != 0
        || publicUri.AbsolutePath != "/"
        || !string.Equals(publicUri.Authority, registryPublicHostSetting, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException(
            "REGISTRY_PUBLIC_HOST must be a host or host:port without scheme, path, query or userinfo");
    registryPublicHost = publicUri.Authority;
}
// язык интерфейса: DEFAULT_LANGUAGE=ru|en|de|es|zh (по умолчанию ru); пользователь может переопределить cookie t2r-lang
var defaultLanguage = (Environment.GetEnvironmentVariable("DEFAULT_LANGUAGE") ?? "ru").Trim().ToLowerInvariant() switch
{
    "en" => "en", "de" => "de", "es" => "es", "zh" => "zh", _ => "ru"
};
var knownLanguages = new[] { "ru", "en", "de", "es", "zh" };

// язык текущего запроса: cookie t2r-lang (ставит переключатель в UI) -> DEFAULT_LANGUAGE
string RequestLang(HttpContext ctx)
{
    var c = ctx.Request.Cookies["t2r-lang"];
    return c != null && knownLanguages.Contains(c) ? c : defaultLanguage;
}

// словари сообщений API (ошибки/успех видны пользователю в интерфейсе)
var ApiMsgs = new Dictionary<string, Dictionary<string, string>>
{
    ["ru"] = new()
    {
        ["noFile"] = "нет файла",
        ["badForm"] = "некорректная форма загрузки",
        ["noManifest"] = "в архиве нет manifest.json",
        ["badTar"] = "файл не похож на docker save tar: {0}",
        ["busy"] = "уже идёт другая загрузка — дождитесь её окончания",
        ["needFileRepo"] = "нужны файл и путь в реестре",
        ["tooBig"] = "файл больше {0} ГБ",
        ["expandedTooBig"] = "размер архива после распаковки больше {0} ГБ",
        ["manifestTooLarge"] = "manifest.json больше {0} МБ",
        ["uploadTimeout"] = "загрузка превысила допустимое время ({0} с)",
        ["uploadCleanupFailed"] = "процесс загрузки не завершился; новые загрузки временно недоступны",
        ["tooManyTags"] = "слишком много меток: максимум {0}",
        ["partialLoaded"] = "{0}: загружены метки {1}; не загружены: {2}",
        ["badRepo"] = "некорректный путь в реестре: только строчные буквы, цифры и разделители . _ - /",
        ["badTag"] = "некорректная метка «{0}»: буквы, цифры, . _ - до 128 символов",
        ["badSourceIndex"] = "некорректный индекс образа в архиве",
        ["deleteOff"] = "удаление отключено (ENABLE_DELETE=false)",
        ["needRepoTag"] = "нужны repo и tag",
        ["badRepoTag"] = "некорректные repo или tag",
        ["registryDown"] = "реестр недоступен",
        ["manifestNotFound"] = "манифест не найден",
        ["noDigest"] = "реестр не отдал digest",
        ["registryStatus"] = "реестр вернул {0}",
        ["loaded"] = "{0}:{1} загружен в реестр",
        ["needDigest"] = "не передан ожидаемый digest манифеста",
        ["digestChanged"] = "метка или манифест изменились — повторите предпросмотр",
        ["aliasCheckFailed"] = "не удалось проверить связанные метки; удаление отменено",
        ["badAliasPreview"] = "некорректный список связанных меток из предпросмотра",
        ["aliasChanged"] = "связанные метки изменились — повторите предпросмотр",
        ["markedDeleted"] = "{0}:{1}: манифест {2} удалён",
        ["catalogUp"] = "{0} репозиториев",
    },
    ["en"] = new()
    {
        ["noFile"] = "no file",
        ["badForm"] = "invalid upload form",
        ["noManifest"] = "manifest.json not found in the archive",
        ["badTar"] = "file does not look like a tar archive created by docker save: {0}",
        ["busy"] = "another upload is in progress — wait for it to finish",
        ["needFileRepo"] = "file and registry path are required",
        ["tooBig"] = "file is larger than {0} GB",
        ["expandedTooBig"] = "expanded archive size is larger than {0} GB",
        ["manifestTooLarge"] = "manifest.json is larger than {0} MB",
        ["uploadTimeout"] = "upload exceeded the allowed time ({0} s)",
        ["uploadCleanupFailed"] = "the upload process did not stop; new uploads are temporarily unavailable",
        ["tooManyTags"] = "too many tags: maximum {0}",
        ["partialLoaded"] = "{0}: pushed tags {1}; failed: {2}",
        ["badRepo"] = "invalid registry path: lowercase letters, digits and separators . _ - / only",
        ["badTag"] = "invalid tag \"{0}\": letters, digits, . _ - up to 128 characters",
        ["badSourceIndex"] = "invalid image index in archive",
        ["deleteOff"] = "delete is disabled (ENABLE_DELETE=false)",
        ["needRepoTag"] = "repo and tag are required",
        ["badRepoTag"] = "invalid repo or tag",
        ["registryDown"] = "registry is unreachable",
        ["manifestNotFound"] = "manifest not found",
        ["noDigest"] = "registry did not return a digest",
        ["registryStatus"] = "registry returned {0}",
        ["loaded"] = "{0}:{1} pushed to the registry",
        ["needDigest"] = "expected manifest digest is required",
        ["digestChanged"] = "the tag or manifest changed — run the preview again",
        ["aliasCheckFailed"] = "could not verify related tags; deletion cancelled",
        ["badAliasPreview"] = "invalid related-tag list from the preview",
        ["aliasChanged"] = "related tags changed — run the preview again",
        ["markedDeleted"] = "{0}:{1}: manifest {2} deleted",
        ["catalogUp"] = "{0} repositories",
    },
    ["de"] = new()
    {
        ["noFile"] = "keine Datei",
        ["badForm"] = "ungültiges Upload-Formular",
        ["noManifest"] = "manifest.json im Archiv nicht gefunden",
        ["badTar"] = "Datei sieht nicht wie ein mit „docker save“ erstelltes TAR-Archiv aus: {0}",
        ["busy"] = "ein anderer Upload läuft bereits — bitte warten",
        ["needFileRepo"] = "Datei und Registry-Pfad sind erforderlich",
        ["tooBig"] = "Datei größer als {0} GB",
        ["expandedTooBig"] = "Größe des entpackten Archivs ist größer als {0} GB",
        ["manifestTooLarge"] = "manifest.json ist größer als {0} MB",
        ["uploadTimeout"] = "Upload überschreitet die zulässige Zeit ({0} s)",
        ["uploadCleanupFailed"] = "Der Upload-Prozess wurde nicht beendet; neue Uploads sind vorübergehend nicht verfügbar",
        ["tooManyTags"] = "zu viele Tags: maximal {0}",
        ["partialLoaded"] = "{0}: hochgeladene Tags {1}; fehlgeschlagen: {2}",
        ["badRepo"] = "ungültiger Registry-Pfad: nur Kleinbuchstaben, Ziffern und Trennzeichen . _ - /",
        ["badTag"] = "ungültiges Tag „{0}“: Buchstaben, Ziffern, . _ - bis 128 Zeichen",
        ["badSourceIndex"] = "ungültiger Image-Index im Archiv",
        ["deleteOff"] = "Löschen ist deaktiviert (ENABLE_DELETE=false)",
        ["needRepoTag"] = "repo und tag sind erforderlich",
        ["badRepoTag"] = "ungültiges repo oder tag",
        ["registryDown"] = "Registry nicht erreichbar",
        ["manifestNotFound"] = "Manifest nicht gefunden",
        ["noDigest"] = "Registry hat keinen Digest geliefert",
        ["registryStatus"] = "Registry antwortete mit {0}",
        ["loaded"] = "{0}:{1} in die Registry hochgeladen",
        ["needDigest"] = "erwarteter Manifest-Digest fehlt",
        ["digestChanged"] = "Tag oder Manifest wurde geändert — Vorschau erneut aufrufen",
        ["aliasCheckFailed"] = "zugehörige Tags konnten nicht geprüft werden; Löschen abgebrochen",
        ["badAliasPreview"] = "ungültige Liste zugehöriger Tags aus der Vorschau",
        ["aliasChanged"] = "zugehörige Tags wurden geändert — Vorschau erneut aufrufen",
        ["markedDeleted"] = "{0}:{1}: Manifest {2} gelöscht",
        ["catalogUp"] = "{0} Repositories",
    },
    ["es"] = new()
    {
        ["noFile"] = "no hay archivo",
        ["badForm"] = "formulario de carga no válido",
        ["noManifest"] = "manifest.json no encontrado en el archivo",
        ["badTar"] = "el archivo no parece un tar de docker save: {0}",
        ["busy"] = "ya hay otra carga en curso — espere a que termine",
        ["needFileRepo"] = "se requieren archivo y ruta del registro",
        ["tooBig"] = "el archivo supera {0} GB",
        ["expandedTooBig"] = "el tamaño del archivo descomprimido supera {0} GB",
        ["manifestTooLarge"] = "manifest.json supera {0} MB",
        ["uploadTimeout"] = "la carga superó el tiempo permitido ({0} s)",
        ["uploadCleanupFailed"] = "el proceso de carga no terminó; las nuevas cargas no están disponibles temporalmente",
        ["tooManyTags"] = "demasiadas etiquetas: máximo {0}",
        ["partialLoaded"] = "{0}: etiquetas subidas {1}; con errores: {2}",
        ["badRepo"] = "ruta del registro no válida: solo minúsculas, dígitos y separadores . _ - /",
        ["badTag"] = "etiqueta «{0}» no válida: letras, dígitos, . _ - hasta 128 caracteres",
        ["badSourceIndex"] = "índice de imagen no válido en el archivo",
        ["deleteOff"] = "eliminación desactivada (ENABLE_DELETE=false)",
        ["needRepoTag"] = "se requieren repo y tag",
        ["badRepoTag"] = "repo o tag no válidos",
        ["registryDown"] = "registro inaccesible",
        ["manifestNotFound"] = "manifiesto no encontrado",
        ["noDigest"] = "el registro no devolvió un digest",
        ["registryStatus"] = "el registro devolvió {0}",
        ["loaded"] = "{0}:{1} cargado en el registro",
        ["needDigest"] = "falta el digest esperado del manifiesto",
        ["digestChanged"] = "la etiqueta o el manifiesto cambiaron; repita la vista previa",
        ["aliasCheckFailed"] = "no se pudieron comprobar las etiquetas relacionadas; eliminación cancelada",
        ["badAliasPreview"] = "lista inválida de etiquetas relacionadas de la vista previa",
        ["aliasChanged"] = "las etiquetas relacionadas cambiaron; repita la vista previa",
        ["markedDeleted"] = "{0}:{1}: manifiesto {2} eliminado",
        ["catalogUp"] = "{0} repositorios",
    },
    ["zh"] = new()
    {
        ["noFile"] = "没有文件",
        ["badForm"] = "上传表单无效",
        ["noManifest"] = "归档文件中没有 manifest.json",
        ["badTar"] = "文件不是 docker save 生成的 tar 归档：{0}",
        ["busy"] = "已有另一个上传在进行 — 请等待其完成",
        ["needFileRepo"] = "需要文件和仓库路径",
        ["tooBig"] = "文件大于 {0} GB",
        ["expandedTooBig"] = "解压后的归档文件大小大于 {0} GB",
        ["manifestTooLarge"] = "manifest.json 大于 {0} MB",
        ["uploadTimeout"] = "上传超过允许时限（{0} 秒）",
        ["uploadCleanupFailed"] = "上传进程未结束；新上传暂时不可用",
        ["tooManyTags"] = "标签过多：最多 {0} 个",
        ["partialLoaded"] = "{0}：已上传标签 {1}；失败：{2}",
        ["badRepo"] = "仓库路径不正确：只能使用小写字母、数字和分隔符 . _ - /",
        ["badTag"] = "标签「{0}」不正确：字母、数字、. _ -，最多 128 个字符",
        ["badSourceIndex"] = "归档文件中的镜像索引无效",
        ["deleteOff"] = "删除功能已禁用 (ENABLE_DELETE=false)",
        ["needRepoTag"] = "需要 repo 和 tag",
        ["badRepoTag"] = "repo 或 tag 不正确",
        ["registryDown"] = "镜像仓库服务不可达",
        ["manifestNotFound"] = "清单未找到",
        ["noDigest"] = "镜像仓库服务未返回 digest",
        ["registryStatus"] = "镜像仓库服务返回 {0}",
        ["loaded"] = "{0}:{1} 已推送到镜像仓库",
        ["needDigest"] = "缺少预期的清单 digest",
        ["digestChanged"] = "标签或清单已发生变化，请重新预览",
        ["aliasCheckFailed"] = "无法验证关联标签，已取消删除",
        ["badAliasPreview"] = "预览中的关联标签列表无效",
        ["aliasChanged"] = "关联标签已发生变化，请重新预览",
        ["markedDeleted"] = "{0}:{1}：清单 {2} 已删除",
        ["catalogUp"] = "{0} 个仓库",
    },
};

// форматирование сообщения по ключу; {0}/{1} подставляются как в string.Format
string Msg(HttpContext ctx, string key, params object[] args) =>
    string.Format(ApiMsgs[RequestLang(ctx)].GetValueOrDefault(key, key), args);

// лимиты тела запроса: по умолчанию Kestrel режет на ~28 МБ, multipart — на 128 МБ
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = maxUploadBytes + 1024 * 1024);
builder.Services.Configure<FormOptions>(o =>
{
    o.MultipartBodyLengthLimit = maxUploadBytes + 1024 * 1024;
    o.MemoryBufferThreshold = 64 * 1024; // большие multipart-файлы буферизовать на диск, не в RAM
});
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession(o =>
{
    o.Cookie.Name = "t2r";
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Strict; // защита от CSRF
    o.IdleTimeout = TimeSpan.FromHours(12);
});
var app = builder.Build();
app.UseSession();

var http = new HttpClient();
var authHeader = registryUser != "" ? Convert.ToBase64String(Encoding.UTF8.GetBytes($"{registryUser}:{registryPassword}")) : null;
const int maxRegistryLinkPages = 1000;

static bool SameRegistryOrigin(Uri expected, Uri candidate) =>
    string.Equals(expected.Scheme, candidate.Scheme, StringComparison.OrdinalIgnoreCase)
    && string.Equals(expected.Host, candidate.Host, StringComparison.OrdinalIgnoreCase)
    && expected.Port == candidate.Port;

async Task<HttpResponseMessage?> SendOrNull(HttpRequestMessage req, CancellationToken cancellationToken = default)
{
    try { return await http.SendAsync(req, cancellationToken); }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        return null; // реестр недоступен или не ответил за время HttpClient.Timeout
    }
}

var repoRx = new Regex(@"^[a-z0-9]+((?:[._]|__|(?>-+))[a-z0-9]+)*(/[a-z0-9]+((?:[._]|__|(?>-+))[a-z0-9]+)*)*$", RegexOptions.Compiled);
var tagRx = new Regex(@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$", RegexOptions.Compiled);
var digestRx = new Regex(@"^(sha256:[a-f0-9]{64}|sha512:[a-f0-9]{128})$", RegexOptions.Compiled);

// Разрешает относительную или абсолютную ссылку и не выпускает запрос за пределы настроенного реестра:
// Basic credentials отправляются только на тот же scheme/host/port.
Uri? ResolveRegistryUri(string reference, Uri? relativeTo, out string? error)
{
    error = null;
    if (!Uri.TryCreate(relativeTo ?? registryBaseUri, reference, out var target))
    {
        error = "invalidLink";
        return null;
    }
    if (!SameRegistryOrigin(registryBaseUri, target) || target.UserInfo.Length != 0)
    {
        error = "crossOriginLink";
        return null;
    }
    return target;
}

// Разбирает несколько Link values и параметры rel; запятые внутри <...> и кавычек не считаются разделителями.
static List<(string Url, HashSet<string> Rels)> ParseLinkHeaders(IEnumerable<string> headerValues)
{
    var result = new List<(string Url, HashSet<string> Rels)>();
    foreach (var headerValue in headerValues)
    {
        var parts = new List<string>();
        var start = 0;
        var inUri = false;
        var inQuote = false;
        for (var i = 0; i < headerValue.Length; i++)
        {
            var ch = headerValue[i];
            if (ch == '<' && !inQuote) inUri = true;
            else if (ch == '>' && !inQuote) inUri = false;
            else if (ch == '"' && !inUri) inQuote = !inQuote;
            else if (ch == ',' && !inUri && !inQuote)
            {
                parts.Add(headerValue[start..i]);
                start = i + 1;
            }
        }
        parts.Add(headerValue[start..]);

        foreach (var rawPart in parts)
        {
            var part = rawPart.Trim();
            if (part.Length == 0) continue;
            var open = part.IndexOf('<');
            var close = open >= 0 ? part.IndexOf('>', open + 1) : -1;
            if (open < 0 || close < 0) continue;
            var url = part[(open + 1)..close].Trim();
            if (url.Length == 0) continue;

            var rels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rest = part[(close + 1)..];
            foreach (var param in rest.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var eq = param.IndexOf('=');
                if (eq <= 0) continue;
                if (!param[..eq].Trim().Equals("rel", StringComparison.OrdinalIgnoreCase)) continue;
                var value = param[(eq + 1)..].Trim();
                if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') value = value[1..^1];
                foreach (var rel in value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    rels.Add(rel);
            }
            result.Add((url, rels));
        }
    }
    return result;
}

// Возвращает клон корня JSON, абсолютную ссылку rel="next" и ключ ошибки (null при успехе).
async Task<(JsonElement? Body, string? Next, string? Error)> RegistryGet(Uri target, CancellationToken cancellationToken)
{
    using var req = new HttpRequestMessage(HttpMethod.Get, target);
    if (authHeader != null) req.Headers.Authorization = new("Basic", authHeader);
    using var resp = await SendOrNull(req, cancellationToken);
    if (resp is null) return (null, null, "registryDown");
    if (!resp.IsSuccessStatusCode) return (null, null, "registryStatus");

    JsonElement body;
    try
    {
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cancellationToken));
        body = doc.RootElement.Clone();
    }
    catch (JsonException) { return (null, null, "badJson"); }

    string? next = null;
    if (resp.Headers.TryGetValues("Link", out var linkValues))
        foreach (var (url, rels) in ParseLinkHeaders(linkValues))
        {
            if (!rels.Contains("next")) continue;
            var resolved = ResolveRegistryUri(url, target, out var linkError);
            if (resolved is null) return (null, null, linkError);
            next = resolved.AbsoluteUri;
            break;
        }
    return (body, next, null);
}

// Идёт по Link rel="next" с лимитом страниц и защитой от циклов. Любая ошибка страницы — ошибка upstream.
async Task<(List<JsonElement>? Pages, string? Error)> RegistryGetPages(string firstReference, CancellationToken cancellationToken)
{
    var pages = new List<JsonElement>();
    var visited = new HashSet<string>(StringComparer.Ordinal);
    string? reference = firstReference;
    while (reference is not null)
    {
        if (pages.Count >= maxRegistryLinkPages) return (null, "tooManyPages");
        var target = ResolveRegistryUri(reference, null, out var resolveError);
        if (target is null) return (null, resolveError);
        if (!visited.Add(target.AbsoluteUri)) return (null, "linkCycle");
        var (body, next, error) = await RegistryGet(target, cancellationToken);
        if (error is not null) return (null, error);
        if (body is null) return (null, "registryDown");
        pages.Add(body.Value);
        reference = next;
    }
    return (pages, null);
}

// Полный список меток репозитория по всем страницам /tags/list.
async Task<(List<string>? Tags, string? Error)> RegistryTags(string repo, CancellationToken cancellationToken)
{
    var (pages, error) = await RegistryGetPages($"/v2/{repo}/tags/list", cancellationToken);
    if (pages is null) return (null, error);

    var tags = new List<string>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    foreach (var page in pages)
    {
        if (!page.TryGetProperty("tags", out var tagsElement) || tagsElement.ValueKind == JsonValueKind.Null) continue;
        if (tagsElement.ValueKind != JsonValueKind.Array) return (null, "badJson");
        foreach (var element in tagsElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String) continue;
            var tag = element.GetString();
            if (!string.IsNullOrEmpty(tag) && seen.Add(tag)) tags.Add(tag);
        }
    }
    return (tags, null);
}

// HEAD не скачивает манифест; Status=null означает сбой сети или timeout.
async Task<(string? Digest, int? Status)> ManifestDigest(string repo, string reference, CancellationToken cancellationToken)
{
    using var req = new HttpRequestMessage(HttpMethod.Head, $"{registryUrl}/v2/{repo}/manifests/{reference}");
    if (authHeader != null) req.Headers.Authorization = new("Basic", authHeader);
    req.Headers.Accept.ParseAdd("application/vnd.docker.distribution.manifest.v2+json");
    req.Headers.Accept.ParseAdd("application/vnd.docker.distribution.manifest.list.v2+json");
    req.Headers.Accept.ParseAdd("application/vnd.oci.image.manifest.v1+json");
    req.Headers.Accept.ParseAdd("application/vnd.oci.image.index.v1+json");
    using var resp = await SendOrNull(req, cancellationToken);
    if (resp is null) return (null, null);
    if (!resp.IsSuccessStatusCode) return (null, (int)resp.StatusCode);
    var digest = resp.Headers.TryGetValues("Docker-Content-Digest", out var values) ? values.FirstOrDefault() : null;
    return (digest, (int)resp.StatusCode);
}

// Определяет digest выбранной метки и все метки с тем же digest. ErrorKey=null только при полной проверке.
async Task<(string? Digest, string[]? Aliases, int? Status, string? ErrorKey)> ResolveManifestAliases(
    string repo, string tag, CancellationToken cancellationToken)
{
    var current = await ManifestDigest(repo, tag, cancellationToken);
    if (current.Status is null) return (null, null, null, "registryDown");
    if (current.Status == 404) return (null, null, current.Status, "manifestNotFound");
    if (current.Status is < 200 or >= 300) return (null, null, current.Status, "registryStatus");
    if (current.Digest is null) return (null, null, current.Status, "noDigest");

    var (tags, tagsError) = await RegistryTags(repo, cancellationToken);
    if (tags is null)
        return (null, null, null,
            tagsError is "registryDown" or "registryStatus" or "badJson" ? "registryDown" : "aliasCheckFailed");
    if (tags.Count == 0) return (null, null, 409, "aliasCheckFailed");

    var lookups = new (string? Digest, int? Status)[tags.Count];
    using var sem = new SemaphoreSlim(8);
    await Task.WhenAll(tags.Select(async (alias, i) =>
    {
        await sem.WaitAsync(cancellationToken);
        try { lookups[i] = await ManifestDigest(repo, alias, cancellationToken); }
        finally { sem.Release(); }
    }));

    if (lookups.Any(x => x.Status is null)) return (null, null, null, "registryDown");
    if (lookups.Any(x => x.Status is < 200 or >= 300 || x.Digest is null))
        return (null, null, 409, "aliasCheckFailed");

    var aliases = tags.Where((_, i) => lookups[i].Digest == current.Digest)
        .OrderBy(alias => alias == tag ? 0 : 1).ThenBy(alias => alias, StringComparer.Ordinal).ToArray();
    if (!aliases.Contains(tag)) return (null, null, 409, "digestChanged");
    return (current.Digest, aliases, current.Status, null);
}

IResult? ManifestResolveError(HttpContext ctx, (string? Digest, string[]? Aliases, int? Status, string? ErrorKey) resolved)
{
    if (resolved.ErrorKey is null) return null;
    var statusCode = resolved.ErrorKey switch
    {
        "manifestNotFound" => 404,
        "aliasCheckFailed" or "digestChanged" => 409,
        _ => 502
    };
    var text = resolved.ErrorKey == "registryStatus"
        ? Msg(ctx, resolved.ErrorKey, resolved.Status ?? 0)
        : Msg(ctx, resolved.ErrorKey);
    return Results.Json(new { error = text }, statusCode: statusCode);
}

async Task<long> CopyLimitedAsync(Stream source, Stream destination, long limit, CancellationToken cancellationToken)
{
    var buffer = new byte[81920];
    long total = 0;
    int read;
    while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
    {
        total += read;
        if (total > limit) throw new UploadTooLargeException();
        await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
    }
    return total;
}

async Task<string> ReadSmallTextAsync(Stream source, CancellationToken cancellationToken)
{
    try
    {
        using var ms = new MemoryStream();
        await CopyLimitedAsync(source, ms, 64 * 1024, cancellationToken);
        return Encoding.UTF8.GetString(ms.ToArray());
    }
    catch (UploadTooLargeException)
    {
        throw new InvalidDataException("Form field is too large");
    }
}

// Multipart читается потоком: файл пишется сразу в итоговый временный tar, без промежуточной копии формы.
async Task<(long FileBytes, string? Repo, string? TagValue, string? SourceIndexValue, bool HasFile, bool DuplicateFile)> ReadUploadMultipartAsync(
    HttpContext ctx, string tmpPath, CancellationToken cancellationToken)
{
    string? boundary = null;
    try
    {
        if (MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var mediaType))
            boundary = mediaType.Boundary.ToString();
    }
    catch (FormatException) { return (0, null, null, null, false, false); }
    if (string.IsNullOrEmpty(boundary)) return (0, null, null, null, false, false);

    var reader = new MultipartReader(boundary, ctx.Request.Body)
    {
        HeadersLengthLimit = 16 * 1024,
        BodyLengthLimit = maxUploadBytes + 1024 * 1024
    };

    long fileBytes = 0;
    string? repo = null;
    string? tagValue = null;
    string? sourceIndexValue = null;
    var hasFile = false;
    var duplicateFile = false;
    MultipartSection? section;
    while ((section = await reader.ReadNextSectionAsync(cancellationToken)) is not null)
    {
        var disposition = section.GetContentDispositionHeader();
        if (disposition is null)
        {
            await section.Body.CopyToAsync(Stream.Null, cancellationToken);
            continue;
        }

        var name = HeaderUtilities.RemoveQuotes(disposition.Name).ToString();
        if (ContentDispositionHeaderValueIdentityExtensions.IsFileDisposition(disposition))
        {
            if (name != "file")
            {
                await section.Body.CopyToAsync(Stream.Null, cancellationToken);
                continue;
            }
            if (hasFile)
            {
                duplicateFile = true;
                await section.Body.CopyToAsync(Stream.Null, cancellationToken);
                continue;
            }

            hasFile = true;
            var fileOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 81920,
                Options = FileOptions.Asynchronous
            };
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using var fs = new FileStream(tmpPath, fileOptions);
            fileBytes = await CopyLimitedAsync(section.Body, fs, maxUploadBytes, cancellationToken);
        }
        else if (ContentDispositionHeaderValueIdentityExtensions.IsFormDisposition(disposition))
        {
            var value = await ReadSmallTextAsync(section.Body, cancellationToken);
            if (name == "repo") repo = value;
            else if (name == "tag") tagValue = value;
            else if (name == "sourceIndex") sourceIndexValue = value;
        }
        else
        {
            await section.Body.CopyToAsync(Stream.Null, cancellationToken);
        }
    }
    return (fileBytes, repo, tagValue, sourceIndexValue, hasFile, duplicateFile);
}

// Читает RepoTags каждого образа из seekable-потока архива. Возвращает null, если manifest.json отсутствует.
async Task<List<List<string>>?> ReadArchiveImagesAsync(Stream stream, CancellationToken cancellationToken)
{
    if (!stream.CanSeek) throw new InvalidDataException("Archive stream is not seekable");
    stream.Position = 0;
    var head = new byte[2];
    await stream.ReadExactlyAsync(head, cancellationToken);
    stream.Position = 0;
    var isGzip = head[0] == 0x1f && head[1] == 0x8b;
    await using var gz = isGzip ? new GZipStream(stream, CompressionMode.Decompress) : null;
    await using var counting = new CountingStream(isGzip ? gz! : stream, maxExpandedBytes);
    await using var tar = new TarReader(counting);
    TarEntry? entry;
    while ((entry = await tar.GetNextEntryAsync(false, cancellationToken)) is not null)
    {
        if (entry.EntryType != TarEntryType.RegularFile || entry.Name is not ("manifest.json" or "./manifest.json"))
            continue;
        if (entry.Length > maxManifestBytes) throw new ManifestTooLargeException();

        using var entryData = entry.DataStream!;
        using var manifestStream = new MemoryStream();
        try { await CopyLimitedAsync(entryData, manifestStream, maxManifestBytes, cancellationToken); }
        catch (UploadTooLargeException) { throw new ManifestTooLargeException(); }
        manifestStream.Position = 0;
        using var doc = JsonDocument.Parse(manifestStream);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("manifest.json root is not an array");

        var images = new List<List<string>>();
        foreach (var item in root.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("manifest.json image entry is not an object");
            var tags = new List<string>();
            if (item.TryGetProperty("RepoTags", out var rt) && rt.ValueKind != JsonValueKind.Null)
            {
                if (rt.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("RepoTags is not an array or null");
                foreach (var tg in rt.EnumerateArray())
                {
                    if (tg.ValueKind != JsonValueKind.String) continue;
                    var tag = tg.GetString();
                    if (!string.IsNullOrEmpty(tag)) tags.Add(tag);
                }
            }
            images.Add(tags);
        }
        return images;
    }
    return null;
}

async Task ValidateExpandedSizeAsync(string path, CancellationToken cancellationToken)
{
    await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
    var head = new byte[2];
    await fs.ReadExactlyAsync(head, cancellationToken);
    fs.Position = 0;
    var isGzip = head[0] == 0x1f && head[1] == 0x8b;
    if (!isGzip)
    {
        if (fs.Length > maxExpandedBytes) throw new ExpandedArchiveTooLargeException();
        return;
    }
    await using var gz = new GZipStream(fs, CompressionMode.Decompress);
    await using var counting = new CountingStream(gz, maxExpandedBytes);
    await counting.CopyToAsync(Stream.Null, 81920, cancellationToken);
}

void DeleteTempFile(string? path)
{
    if (string.IsNullOrWhiteSpace(path)) return;
    try { File.Delete(path); }
    catch (Exception ex) { app.Logger.LogError(ex, "Failed to delete temporary file {TempPath}", path); }
}

bool UploadTimedOut(HttpContext ctx, CancellationTokenSource timeoutCts) =>
    timeoutCts.IsCancellationRequested && !ctx.RequestAborted.IsCancellationRequested;

string FormatGoDuration(TimeSpan remaining)
{
    var totalSeconds = (long)Math.Ceiling(remaining.TotalSeconds);
    if (totalSeconds <= 0) return "0s";
    if (totalSeconds < 3600) return $"{totalSeconds}s";
    var hours = totalSeconds / 3600;
    var minutes = totalSeconds % 3600 / 60;
    var seconds = totalSeconds % 60;
    return $"{hours}h{minutes}m{seconds}s";
}

IResult Html(string body) => Results.Content(body, "text/html; charset=utf-8");

var LoginDict = new Dictionary<string, (string Title, string Heading, string Hint, string Error, string Placeholder, string Button, string HtmlLang)>()
{
    ["ru"] = ("Вход — tar2registry", "Реестр образов", "Вход по паролю", "Неверный пароль", "Пароль", "Войти", "ru"),
    ["en"] = ("Sign in — tar2registry", "Image registry", "Password sign-in", "Wrong password", "Password", "Sign in", "en"),
    ["de"] = ("Anmelden — tar2registry", "Image-Registry", "Anmeldung per Passwort", "Falsches Passwort", "Passwort", "Anmelden", "de"),
    ["es"] = ("Acceso — tar2registry", "Registro de imágenes", "Acceso por contraseña", "Contraseña incorrecta", "Contraseña", "Entrar", "es"),
    ["zh"] = ("登录 — tar2registry", "镜像仓库", "密码登录", "密码错误", "密码", "登录", "zh"),
};

IResult LoginPage(string lang, string? error)
{
    var t = LoginDict[lang];
    return Html(
        $"<!doctype html><html lang={t.HtmlLang}><meta charset=utf-8><meta name=viewport content='width=device-width, initial-scale=1'>"
        + $"<title>{t.Title}</title><style>"
        + ":root{--bg:#0d1117;--panel:#161b22;--line:#30363d;--text:#e6edf3;--text-2:#9198a1;--blue:#58a6ff;--green:#238636;--red:#f85149}"
        + "body{font-family:-apple-system,BlinkMacSystemFont,'Segoe UI','Noto Sans',Helvetica,Arial,sans-serif;background:var(--bg);color:var(--text);max-width:340px;margin:12vh auto;padding:0 16px;font-size:14px}"
        + ".card{background:var(--panel);border:1px solid var(--line);border-radius:6px;padding:24px 20px}"
        + "h2{margin:0;font-size:16px}.hint{color:var(--text-2);font-size:13px;margin:2px 0 16px}"
        + "input{width:100%;padding:8px 12px;margin:6px 0 14px;box-sizing:border-box;border-radius:6px;border:1px solid var(--line);background:var(--bg);color:var(--text);font-size:14px}"
        + "input:focus{outline:2px solid var(--blue);outline-offset:-1px}"
        + "button{width:100%;padding:8px;border:none;border-radius:6px;background:var(--green);color:#fff;font-size:14px;font-weight:500;cursor:pointer}"
        + "button:hover{background:#2ea043}"
        + "b{color:var(--red);display:block;margin-bottom:8px;font-weight:500;font-size:13px}"
        + ".langs{position:fixed;top:12px;right:12px;font-size:12px}.langs a{color:var(--text-2);text-decoration:none;margin-left:8px}.langs a.cur{color:var(--blue)}"
        + "</style><body>"
        + $"<nav class=langs>{string.Join("", knownLanguages.Select(l => $"<a href='/login?lang={l}'{(l == lang ? " class=cur" : "")}>{l.ToUpperInvariant()}</a>"))}</nav>"
        + $"<div class=card><h2>{t.Heading}</h2><p class=hint>{t.Hint}</p>"
        + (error == "1" ? $"<b>{t.Error}</b>" : "")
        + $"<form method=post><input type=password name=password placeholder={t.Placeholder} autofocus><button>{t.Button}</button></form></div></body></html>");
}

app.MapGet("/login", (HttpContext ctx, string? e, string? lang) =>
{
    var selected = lang != null && knownLanguages.Contains(lang) ? lang : RequestLang(ctx);
    if (lang != null && knownLanguages.Contains(lang))
        ctx.Response.Cookies.Append("t2r-lang", lang, new CookieOptions
        {
            Path = "/", MaxAge = TimeSpan.FromDays(365), SameSite = SameSiteMode.Strict
        });
    return LoginPage(selected, e);
});

// примитивный rate-limit входа: растущая задержка после 5 неудач с одного IP
var loginFails = new ConcurrentDictionary<string, (int Count, DateTime Since)>();

app.MapPost("/login", async (HttpContext ctx) =>
{
    // форма входа не должна принимать multipart-файлы и большие тела как /api/upload
    const long maxLoginBodySize = 64 * 1024;
    if (ctx.Request.ContentLength > maxLoginBodySize) return Results.StatusCode(413);
    var bodySizeLimit = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (bodySizeLimit is { IsReadOnly: false }) bodySizeLimit.MaxRequestBodySize = maxLoginBodySize;
    if (!string.Equals(ctx.Request.ContentType?.Split(';', 2)[0].Trim(),
            "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
        return Results.StatusCode(415);

    var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
    var now = DateTime.UtcNow;
    var attempt = loginFails.GetOrAdd(ip, _ => (0, now));
    if (now - attempt.Since > TimeSpan.FromMinutes(15)) attempt = (0, now);
    if (attempt.Count >= 5) await Task.Delay(Math.Min(attempt.Count - 4, 10) * 2000);

    var form = await ctx.Request.ReadFormAsync();
    var ok = CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes(form["password"].ToString()), Encoding.UTF8.GetBytes(appPassword));
    if (ok)
    {
        loginFails.TryRemove(ip, out _);
        ctx.Session.SetString("ok", "1");
        return Results.Redirect("/");
    }
    loginFails[ip] = (attempt.Count + 1, attempt.Since);
    return Results.Redirect("/login?e=1");
});

app.MapGet("/logout", (HttpContext ctx) => { ctx.Session.Clear(); return Results.Redirect("/login"); });

app.MapGet("/healthz", () => Results.Ok("ok"));

// защита: всё, кроме /login и /healthz, за паролем (если он задан)
app.Use(async (ctx, next) =>
{
    if (appPassword == "" || ctx.Session.GetString("ok") == "1"
        || ctx.Request.Path.StartsWithSegments("/login")
        || ctx.Request.Path.StartsWithSegments("/healthz"))
    {
        await next();
    }
    else if (ctx.Request.Path.StartsWithSegments("/api"))
    {
        ctx.Response.StatusCode = 401;
        await ctx.Response.WriteAsJsonAsync(new { error = "unauthorized" });
    }
    else
    {
        ctx.Response.Redirect("/login");
    }
});

// ---------- витрина ----------

app.MapGet("/api/catalog", async (HttpContext ctx) =>
{
    var cancellationToken = ctx.RequestAborted;
    // _catalog и /tags/list пагинированы — общий helper идёт по Link: rel="next"
    var (pages, _) = await RegistryGetPages("/v2/_catalog?n=1000", cancellationToken);
    if (pages is null) return Results.StatusCode(502);

    var names = new List<string>();
    foreach (var page in pages)
        if (page.TryGetProperty("repositories", out var rs) && rs.ValueKind == JsonValueKind.Array)
            names.AddRange(rs.EnumerateArray().Select(e => e.GetString()).Where(s => s != null)!);

    // теги — параллельно, не более 8 запросов к реестру одновременно
    var tagsByRepo = new List<string>?[names.Count];
    using var sem = new SemaphoreSlim(8);
    await Task.WhenAll(names.Select(async (name, i) =>
    {
        await sem.WaitAsync(cancellationToken);
        try
        {
            var (tags, _) = await RegistryTags(name, cancellationToken);
            if (tags is null) return; // не выдавать ошибку запроса за репозиторий без меток
            tagsByRepo[i] = tags.OrderDescending(StringComparer.Ordinal).ToList();
        }
        finally { sem.Release(); }
    }));
    if (tagsByRepo.Any(tags => tags is null)) return Results.StatusCode(502);

    var repos = names.Select((name, i) => new { name, tags = tagsByRepo[i] });
    return Results.Json(new { registryHost = registryPublicHost, enableDelete, language = defaultLanguage, repos });
});

// ---------- разбор tar ----------

var uploadGate = new SemaphoreSlim(1, 1); // одновременно только один inspect/upload: tar пишется на диск целиком

app.MapPost("/api/inspect", async (HttpContext ctx) =>
{
    if (!ctx.Request.HasFormContentType)
        return Results.Json(new { error = Msg(ctx, "noFile") }, statusCode: 400);
    if (ctx.Request.ContentLength > maxUploadBytes + 1024 * 1024)
        return Results.Json(new { error = Msg(ctx, "tooBig", maxUploadGb) }, statusCode: 413);
    if (!await uploadGate.WaitAsync(0))
        return Results.Json(new { error = Msg(ctx, "busy") }, statusCode: 409);
    var tmp = Path.Combine(uploadTmpDir, "t2r-" + Guid.NewGuid() + ".tar");
    using var timeoutCts = new CancellationTokenSource(uploadTimeout);
    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, timeoutCts.Token);
    try
    {
        Directory.CreateDirectory(uploadTmpDir);
        (long FileBytes, string? Repo, string? TagValue, string? SourceIndexValue, bool HasFile, bool DuplicateFile) parsed;
        try { parsed = await ReadUploadMultipartAsync(ctx, tmp, linkedCts.Token); }
        catch (UploadTooLargeException)
        {
            return Results.Json(new { error = Msg(ctx, "tooBig", maxUploadGb) }, statusCode: 413);
        }
        catch (InvalidDataException)
        {
            return Results.Json(new { error = Msg(ctx, "badForm") }, statusCode: 400);
        }
        if (UploadTimedOut(ctx, timeoutCts))
            return Results.Json(new { error = Msg(ctx, "uploadTimeout", uploadTimeoutSeconds) }, statusCode: 504);
        if (!parsed.HasFile || parsed.DuplicateFile || parsed.FileBytes == 0)
            return Results.Json(new { error = Msg(ctx, "noFile") }, statusCode: 400);

        try
        {
            await using var fs = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
            var images = await ReadArchiveImagesAsync(fs, linkedCts.Token);
            if (images is null) return Results.Json(new { error = Msg(ctx, "noManifest") }, statusCode: 400);
            if (UploadTimedOut(ctx, timeoutCts))
                return Results.Json(new { error = Msg(ctx, "uploadTimeout", uploadTimeoutSeconds) }, statusCode: 504);
            var repoTags = images.SelectMany(tags => tags).ToList();
            var imageInfos = images.Select((tags, index) => new { index, repoTags = tags }).ToList();
            return Results.Json(new { repoTags, images = imageInfos });
        }
        catch (ExpandedArchiveTooLargeException)
        {
            return Results.Json(new { error = Msg(ctx, "expandedTooBig", maxExpandedGb) }, statusCode: 413);
        }
        catch (ManifestTooLargeException)
        {
            return Results.Json(new { error = Msg(ctx, "manifestTooLarge", maxManifestBytes / 1024 / 1024) }, statusCode: 413);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Results.Json(new { error = Msg(ctx, "badTar", ex.Message) }, statusCode: 400);
        }
    }
    catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
    {
        return Results.Json(new { error = Msg(ctx, "tooBig", maxUploadGb) }, statusCode: 413);
    }
    catch (OperationCanceledException)
    {
        if (UploadTimedOut(ctx, timeoutCts))
            return Results.Json(new { error = Msg(ctx, "uploadTimeout", uploadTimeoutSeconds) }, statusCode: 504);
        return Results.StatusCode(499);
    }
    catch (Exception ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: 500);
    }
    finally
    {
        DeleteTempFile(tmp);
        uploadGate.Release();
    }
}).DisableAntiforgery();

// ---------- загрузка ----------

app.MapPost("/api/upload", async (HttpContext ctx) =>
{
    if (!ctx.Request.HasFormContentType)
        return Results.Json(new { error = Msg(ctx, "needFileRepo") }, statusCode: 400);
    if (ctx.Request.ContentLength > maxUploadBytes + 1024 * 1024)
        return Results.Json(new { error = Msg(ctx, "tooBig", maxUploadGb) }, statusCode: 413);
    if (!await uploadGate.WaitAsync(0))
        return Results.Json(new { error = Msg(ctx, "busy") }, statusCode: 409);
    var tmp = Path.Combine(uploadTmpDir, "t2r-" + Guid.NewGuid() + ".tar");
    string? authFile = null;
    var processStillRunning = false;
    var succeededTags = new List<string>();
    var failedTags = new List<(string Tag, string Error)>();
    var uploadStarted = DateTimeOffset.UtcNow;
    using var timeoutCts = new CancellationTokenSource(uploadTimeout);
    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, timeoutCts.Token);
    try
    {
        Directory.CreateDirectory(uploadTmpDir);
        (long FileBytes, string? Repo, string? TagValue, string? SourceIndexValue, bool HasFile, bool DuplicateFile) parsed;
        try { parsed = await ReadUploadMultipartAsync(ctx, tmp, linkedCts.Token); }
        catch (UploadTooLargeException)
        {
            return Results.Json(new { error = Msg(ctx, "tooBig", maxUploadGb) }, statusCode: 413);
        }
        catch (InvalidDataException)
        {
            return Results.Json(new { error = Msg(ctx, "badForm") }, statusCode: 400);
        }

        var repo = (parsed.Repo ?? string.Empty).Trim().Trim('/');
        // метки через запятую или пробел: "latest, 2026.11.25-faf0f72"
        var tags = (parsed.TagValue ?? string.Empty)
            .Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (tags.Count == 0) tags.Add("latest");
        if (!parsed.HasFile || parsed.DuplicateFile || parsed.FileBytes == 0 || repo == "")
            return Results.Json(new { error = Msg(ctx, "needFileRepo") }, statusCode: 400);
        if (!repoRx.IsMatch(repo))
            return Results.Json(new { error = Msg(ctx, "badRepo") }, statusCode: 400);
        foreach (var tag in tags)
            if (!tagRx.IsMatch(tag))
                return Results.Json(new { error = Msg(ctx, "badTag", tag) }, statusCode: 400);
        if (tags.Count > maxUploadTags)
            return Results.Json(new { error = Msg(ctx, "tooManyTags", maxUploadTags) }, statusCode: 400);
        var sourceIndex = 0;
        if (!string.IsNullOrWhiteSpace(parsed.SourceIndexValue)
            && !int.TryParse(parsed.SourceIndexValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out sourceIndex))
            return Results.Json(new { error = Msg(ctx, "badSourceIndex") }, statusCode: 400);
        if (sourceIndex < 0)
            return Results.Json(new { error = Msg(ctx, "badSourceIndex") }, statusCode: 400);
        if (UploadTimedOut(ctx, timeoutCts))
            return Results.Json(new { error = Msg(ctx, "uploadTimeout", uploadTimeoutSeconds) }, statusCode: 504);

        // Preflight по уже записанному временному файлу: образы, размер manifest.json и полный распакованный размер.
        var archiveImageCount = 1;
        try
        {
            await using var archive = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
            var images = await ReadArchiveImagesAsync(archive, linkedCts.Token);
            if (images is null) return Results.Json(new { error = Msg(ctx, "noManifest") }, statusCode: 400);
            if (images.Count == 0)
                return Results.Json(new { error = Msg(ctx, "badTar", "manifest.json contains no images") }, statusCode: 400);
            if (sourceIndex >= images.Count)
                return Results.Json(new { error = Msg(ctx, "badSourceIndex") }, statusCode: 400);
            archiveImageCount = images.Count;
            await ValidateExpandedSizeAsync(tmp, linkedCts.Token);
        }
        catch (ExpandedArchiveTooLargeException)
        {
            return Results.Json(new { error = Msg(ctx, "expandedTooBig", maxExpandedGb) }, statusCode: 413);
        }
        catch (ManifestTooLargeException)
        {
            return Results.Json(new { error = Msg(ctx, "manifestTooLarge", maxManifestBytes / 1024 / 1024) }, statusCode: 413);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            return Results.Json(new { error = Msg(ctx, "badTar", ex.Message) }, statusCode: 400);
        }
        if (UploadTimedOut(ctx, timeoutCts))
            return Results.Json(new { error = Msg(ctx, "uploadTimeout", uploadTimeoutSeconds) }, statusCode: 504);

        // креды — во временный authfile, а не в командную строку (видна в ps)
        if (authHeader != null)
        {
            authFile = Path.Combine(uploadTmpDir, "t2r-auth-" + Guid.NewGuid() + ".json");
            var authOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 4096,
                Options = FileOptions.Asynchronous
            };
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                authOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using var authStream = new FileStream(authFile, authOptions);
            var authJson = JsonSerializer.Serialize(new
            {
                auths = new Dictionary<string, object> { [registryAuthority] = new { auth = authHeader } }
            });
            await authStream.WriteAsync(Encoding.UTF8.GetBytes(authJson), linkedCts.Token);
        }

        void AddRemainingFailed(string error)
        {
            var handled = succeededTags.Count + failedTags.Count;
            foreach (var remainingTag in tags.Skip(handled)) failedTags.Add((remainingTag, error));
        }

        IResult TagFailureResult(string errorText, int statusCode) => Results.Json(new
        {
            ok = false,
            partial = succeededTags.Count > 0,
            succeededTags,
            failedTags = failedTags.Select(f => new { tag = f.Tag, error = f.Error }).ToList(),
            error = errorText,
            message = errorText
        }, statusCode: statusCode);

        foreach (var tag in tags)
        {
            if (UploadTimedOut(ctx, timeoutCts))
            {
                var timeoutText = Msg(ctx, "uploadTimeout", uploadTimeoutSeconds);
                AddRemainingFailed(timeoutText);
                return TagFailureResult(timeoutText, 504);
            }
            var remaining = uploadStarted + uploadTimeout - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                var timeoutText = Msg(ctx, "uploadTimeout", uploadTimeoutSeconds);
                AddRemainingFailed(timeoutText);
                return TagFailureResult(timeoutText, 504);
            }

            var psi = new ProcessStartInfo
            {
                FileName = skopeoPath,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = false, // stdout skopeo идёт в лог контейнера
            };
            psi.ArgumentList.Add("--command-timeout");
            psi.ArgumentList.Add(FormatGoDuration(remaining));
            // skopeo также складывает большие временные файлы в настроенный uploadTmpDir, а не только в /var/tmp
            psi.ArgumentList.Add("--tmpdir");
            psi.ArgumentList.Add(uploadTmpDir);
            psi.ArgumentList.Add("copy");
            psi.ArgumentList.Add($"--dest-tls-verify={(registryTlsVerify ? "true" : "false")}");
            if (authFile != null) { psi.ArgumentList.Add("--dest-authfile"); psi.ArgumentList.Add(authFile); }
            psi.ArgumentList.Add(archiveImageCount == 1 ? $"docker-archive:{tmp}" : $"docker-archive:{tmp}:@{sourceIndex}");
            psi.ArgumentList.Add($"docker://{registryAuthority}/{repo}:{tag}");
            Process? startedProcess = null;
            try { startedProcess = Process.Start(psi); }
            catch (Exception ex)
            {
                failedTags.Add((tag, ex.Message));
                continue;
            }
            using var p = startedProcess!;
            // читать stderr параллельно с ожиданием, иначе буфер pipe переполнится и процесс зависнет
            var errTask = p.StandardError.ReadToEndAsync();
            string err;
            try
            {
                await p.WaitForExitAsync(linkedCts.Token);
                using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                err = await errTask.WaitAsync(drainCts.Token);
            }
            catch (OperationCanceledException)
            {
                var timedOut = UploadTimedOut(ctx, timeoutCts);
                if (!p.HasExited)
                {
                    try { p.Kill(entireProcessTree: true); }
                    catch (Exception ex)
                    {
                        if (!p.HasExited)
                        {
                            processStillRunning = true;
                            app.Logger.LogError(ex, "Failed to kill skopeo process for {Repo}:{Tag}", repo, tag);
                        }
                    }
                }
                if (!p.HasExited)
                {
                    try
                    {
                        using var killCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        await p.WaitForExitAsync(killCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        processStillRunning = true;
                        app.Logger.LogError("Skopeo process for {Repo}:{Tag} did not exit within 10 seconds after Kill", repo, tag);
                    }
                    catch (Exception ex)
                    {
                        processStillRunning = true;
                        app.Logger.LogError(ex, "Failed while waiting for skopeo process for {Repo}:{Tag} to exit", repo, tag);
                    }
                }
                if (processStillRunning)
                {
                    var cleanupText = Msg(ctx, "uploadCleanupFailed");
                    failedTags.Add((tag, cleanupText));
                    AddRemainingFailed(cleanupText);
                    return TagFailureResult(cleanupText, 500);
                }

                try
                {
                    using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    _ = await errTask.WaitAsync(drainCts.Token);
                }
                catch (Exception ex)
                {
                    app.Logger.LogError(ex, "Failed to drain skopeo stderr for {Repo}:{Tag}", repo, tag);
                    var cleanupText = Msg(ctx, "uploadCleanupFailed");
                    failedTags.Add((tag, cleanupText));
                    AddRemainingFailed(cleanupText);
                    return TagFailureResult(cleanupText, 500);
                }

                if (timedOut)
                {
                    var timeoutText = Msg(ctx, "uploadTimeout", uploadTimeoutSeconds);
                    failedTags.Add((tag, timeoutText));
                    AddRemainingFailed(timeoutText);
                    return TagFailureResult(timeoutText, 504);
                }
                app.Logger.LogWarning(
                    "Upload aborted by client for {Repo} after {SucceededCount} succeeded and {FailedCount} failed tags; current tag {Tag} did not complete",
                    repo, succeededTags.Count, failedTags.Count, tag);
                throw;
            }
            catch (Exception ex)
            {
                app.Logger.LogError(ex, "Failed to read skopeo stderr for {Repo}:{Tag}", repo, tag);
                var cleanupText = Msg(ctx, "uploadCleanupFailed");
                failedTags.Add((tag, cleanupText));
                AddRemainingFailed(cleanupText);
                return TagFailureResult(cleanupText, 500);
            }
            if (p.ExitCode == 0) succeededTags.Add(tag);
            else failedTags.Add((tag, $"skopeo ({repo}:{tag}): " + err[^Math.Min(err.Length, 800)..]));
            if (UploadTimedOut(ctx, timeoutCts))
            {
                var timeoutText = Msg(ctx, "uploadTimeout", uploadTimeoutSeconds);
                AddRemainingFailed(timeoutText);
                return TagFailureResult(timeoutText, 504);
            }
        }
        if (failedTags.Count > 0)
        {
            var partial = succeededTags.Count > 0;
            var errorText = partial
                ? Msg(ctx, "partialLoaded", repo, string.Join(", ", succeededTags), string.Join(", ", failedTags.Select(f => f.Tag)))
                : failedTags[0].Error;
            return TagFailureResult(errorText, partial ? 207 : 500);
        }
        return Results.Json(new { ok = true, message = Msg(ctx, "loaded", repo, string.Join(", ", tags)), succeededTags, failedTags = Array.Empty<object>() });
    }
    catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
    {
        return Results.Json(new { error = Msg(ctx, "tooBig", maxUploadGb) }, statusCode: 413);
    }
    catch (OperationCanceledException)
    {
        if (processStillRunning)
            return Results.Json(new { error = Msg(ctx, "uploadCleanupFailed") }, statusCode: 500);
        if (UploadTimedOut(ctx, timeoutCts))
        {
            var timeoutText = Msg(ctx, "uploadTimeout", uploadTimeoutSeconds);
            return Results.Json(new
            {
                ok = false,
                partial = succeededTags.Count > 0,
                succeededTags,
                failedTags = failedTags.Select(f => new { tag = f.Tag, error = f.Error }).ToList(),
                error = timeoutText,
                message = timeoutText
            }, statusCode: 504);
        }
        return Results.StatusCode(499);
    }
    catch (Exception ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: 500);
    }
    finally
    {
        DeleteTempFile(tmp);
        DeleteTempFile(authFile);
        if (processStillRunning)
        {
            app.Logger.LogError("Upload gate was not released because a skopeo process is still running");
        }
        else
        {
            uploadGate.Release();
        }
    }
}).DisableAntiforgery();

// ---------- удаление манифеста с предпросмотром ----------

app.MapGet("/api/delete/preview", async (HttpContext ctx, string? repo, string? tag) =>
{
    if (!enableDelete) return Results.Json(new { error = Msg(ctx, "deleteOff") }, statusCode: 403);
    repo = repo?.Trim('/') ?? "";
    tag ??= "";
    if (repo == "" || tag == "") return Results.Json(new { error = Msg(ctx, "needRepoTag") }, statusCode: 400);
    if (!repoRx.IsMatch(repo) || !tagRx.IsMatch(tag))
        return Results.Json(new { error = Msg(ctx, "badRepoTag") }, statusCode: 400);

    var resolved = await ResolveManifestAliases(repo, tag, ctx.RequestAborted);
    if (ManifestResolveError(ctx, resolved) is { } error) return error;
    return Results.Json(new { repo, tag, digest = resolved.Digest, aliases = resolved.Aliases });
});

app.MapPost("/api/delete", async (HttpContext ctx) =>
{
    if (!enableDelete) return Results.Json(new { error = Msg(ctx, "deleteOff") }, statusCode: 403);
    if (!ctx.Request.HasFormContentType)
        return Results.Json(new { error = Msg(ctx, "needRepoTag") }, statusCode: 400);
    var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
    var repo = form["repo"].ToString().Trim('/');
    var tag = form["tag"].ToString();
    var expectedDigest = form["expectedDigest"].ToString().Trim();
    if (repo == "" || tag == "") return Results.Json(new { error = Msg(ctx, "needRepoTag") }, statusCode: 400);
    if (!repoRx.IsMatch(repo) || !tagRx.IsMatch(tag))
        return Results.Json(new { error = Msg(ctx, "badRepoTag") }, statusCode: 400);
    if (!digestRx.IsMatch(expectedDigest))
        return Results.Json(new { error = Msg(ctx, "needDigest") }, statusCode: 400);
    var expectedAliases = form["alias"].Select(x => (x ?? string.Empty).Trim()).Where(x => x != "").ToArray();
    if (expectedAliases.Length == 0 || expectedAliases.Any(alias => !tagRx.IsMatch(alias))
        || !expectedAliases.Contains(tag) || expectedAliases.Distinct(StringComparer.Ordinal).Count() != expectedAliases.Length)
        return Results.Json(new { error = Msg(ctx, "badAliasPreview") }, statusCode: 400);

    // Метка и полный набор связанных меток должны совпадать с тем, что пользователь видел в предпросмотре.
    var resolved = await ResolveManifestAliases(repo, tag, ctx.RequestAborted);
    if (ManifestResolveError(ctx, resolved) is { } error) return error;
    if (resolved.Digest != expectedDigest)
        return Results.Json(new { error = Msg(ctx, "digestChanged") }, statusCode: 409);
    var aliasesChanged = resolved.Aliases!.Length != expectedAliases.Length
        || resolved.Aliases.Any(alias => !expectedAliases.Contains(alias, StringComparer.Ordinal));
    if (aliasesChanged)
        return Results.Json(new { error = Msg(ctx, "aliasChanged") }, statusCode: 409);

    using var del = new HttpRequestMessage(HttpMethod.Delete, $"{registryUrl}/v2/{repo}/manifests/{expectedDigest}");
    if (authHeader != null) del.Headers.Authorization = new("Basic", authHeader);
    using var resp = await SendOrNull(del, ctx.RequestAborted);
    if (resp is null) return Results.Json(new { error = Msg(ctx, "registryDown") }, statusCode: 502);
    if ((int)resp.StatusCode == 404) return Results.Json(new { error = Msg(ctx, "digestChanged") }, statusCode: 409);
    return resp.IsSuccessStatusCode
        ? Results.Json(new { ok = true, message = Msg(ctx, "markedDeleted", repo, tag, expectedDigest), deletedManifest = expectedDigest })
        : Results.Json(new { error = Msg(ctx, "registryStatus", (int)resp.StatusCode) }, statusCode: 502);
}).DisableAntiforgery();

// ---------- статика ----------

app.UseDefaultFiles();
app.UseStaticFiles();

app.Run();

// Поток только для чтения и последовательного подсчёта распакованных байтов.
sealed class CountingStream(Stream inner, long limit) : Stream
{
    private long _count;

    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => _count;
        set => throw new NotSupportedException();
    }

    private int Add(int read)
    {
        if (read <= 0) return read;
        _count += read;
        if (_count > limit) throw new ExpandedArchiveTooLargeException();
        return read;
    }

    public override int Read(byte[] buffer, int offset, int count) => Add(inner.Read(buffer, offset, count));
    public override int Read(Span<byte> buffer) => Add(inner.Read(buffer));
    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        Add(await inner.ReadAsync(buffer, offset, count, cancellationToken));
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Add(await inner.ReadAsync(buffer, cancellationToken));
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}

sealed class UploadTooLargeException : Exception { }
sealed class ExpandedArchiveTooLargeException : Exception { }
sealed class ManifestTooLargeException : Exception { }
