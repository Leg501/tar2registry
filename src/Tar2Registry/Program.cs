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

var builder = WebApplication.CreateBuilder(args);

var registryUrl = (Environment.GetEnvironmentVariable("REGISTRY_URL") ?? "http://registry:5000").TrimEnd('/');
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
var skopeoPath = Environment.GetEnvironmentVariable("SKOPEO_PATH") ?? "skopeo";
var registryHost = registryUrl.Contains("//") ? registryUrl.Split("//", 2)[1] : registryUrl;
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
        ["noManifest"] = "в архиве нет manifest.json",
        ["badTar"] = "файл не похож на docker save tar: {0}",
        ["busy"] = "уже идёт другая загрузка — дождитесь её окончания",
        ["needFileRepo"] = "нужны файл и путь в реестре",
        ["tooBig"] = "файл больше {0} ГБ",
        ["badRepo"] = "некорректный путь в реестре: только строчные буквы, цифры и разделители . _ - /",
        ["badTag"] = "некорректная метка «{0}»: буквы, цифры, . _ - до 128 символов",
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
        ["aliasListIncomplete"] = "список меток пагинирован: безопасная проверка aliases пока невозможна",
        ["badAliasPreview"] = "некорректный список связанных меток из предпросмотра",
        ["aliasChanged"] = "связанные метки изменились — повторите предпросмотр",
        ["markedDeleted"] = "{0}:{1}: манифест {2} удалён",
        ["catalogUp"] = "{0} репозиториев",
    },
    ["en"] = new()
    {
        ["noFile"] = "no file",
        ["noManifest"] = "manifest.json not found in the archive",
        ["badTar"] = "file does not look like a tar archive created by docker save: {0}",
        ["busy"] = "another upload is in progress — wait for it to finish",
        ["needFileRepo"] = "file and registry path are required",
        ["tooBig"] = "file is larger than {0} GB",
        ["badRepo"] = "invalid registry path: lowercase letters, digits and separators . _ - / only",
        ["badTag"] = "invalid tag \"{0}\": letters, digits, . _ - up to 128 characters",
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
        ["aliasListIncomplete"] = "the tag list is paginated, so all aliases cannot be verified safely yet",
        ["badAliasPreview"] = "invalid related-tag list from the preview",
        ["aliasChanged"] = "related tags changed — run the preview again",
        ["markedDeleted"] = "{0}:{1}: manifest {2} deleted",
        ["catalogUp"] = "{0} repositories",
    },
    ["de"] = new()
    {
        ["noFile"] = "keine Datei",
        ["noManifest"] = "manifest.json im Archiv nicht gefunden",
        ["badTar"] = "Datei sieht nicht wie ein mit „docker save“ erstelltes TAR-Archiv aus: {0}",
        ["busy"] = "ein anderer Upload läuft bereits — bitte warten",
        ["needFileRepo"] = "Datei und Registry-Pfad sind erforderlich",
        ["tooBig"] = "Datei größer als {0} GB",
        ["badRepo"] = "ungültiger Registry-Pfad: nur Kleinbuchstaben, Ziffern und Trennzeichen . _ - /",
        ["badTag"] = "ungültiges Tag „{0}“: Buchstaben, Ziffern, . _ - bis 128 Zeichen",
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
        ["aliasListIncomplete"] = "Tag-Liste ist paginiert; Aliase können derzeit nicht sicher geprüft werden",
        ["badAliasPreview"] = "ungültige Liste zugehöriger Tags aus der Vorschau",
        ["aliasChanged"] = "zugehörige Tags wurden geändert — Vorschau erneut aufrufen",
        ["markedDeleted"] = "{0}:{1}: Manifest {2} gelöscht",
        ["catalogUp"] = "{0} Repositories",
    },
    ["es"] = new()
    {
        ["noFile"] = "no hay archivo",
        ["noManifest"] = "manifest.json no encontrado en el archivo",
        ["badTar"] = "el archivo no parece un tar de docker save: {0}",
        ["busy"] = "ya hay otra carga en curso — espere a que termine",
        ["needFileRepo"] = "se requieren archivo y ruta del registro",
        ["tooBig"] = "el archivo supera {0} GB",
        ["badRepo"] = "ruta del registro no válida: solo minúsculas, dígitos y separadores . _ - /",
        ["badTag"] = "etiqueta «{0}» no válida: letras, dígitos, . _ - hasta 128 caracteres",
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
        ["aliasListIncomplete"] = "la lista de etiquetas está paginada; aún no es posible comprobar todos los aliases con seguridad",
        ["badAliasPreview"] = "lista inválida de etiquetas relacionadas de la vista previa",
        ["aliasChanged"] = "las etiquetas relacionadas cambiaron; repita la vista previa",
        ["markedDeleted"] = "{0}:{1}: manifiesto {2} eliminado",
        ["catalogUp"] = "{0} repositorios",
    },
    ["zh"] = new()
    {
        ["noFile"] = "没有文件",
        ["noManifest"] = "归档文件中没有 manifest.json",
        ["badTar"] = "文件不是 docker save 生成的 tar 归档：{0}",
        ["busy"] = "已有另一个上传在进行 — 请等待其完成",
        ["needFileRepo"] = "需要文件和仓库路径",
        ["tooBig"] = "文件大于 {0} GB",
        ["badRepo"] = "仓库路径不正确：只能使用小写字母、数字和分隔符 . _ - /",
        ["badTag"] = "标签「{0}」不正确：字母、数字、. _ -，最多 128 个字符",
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
        ["aliasListIncomplete"] = "标签列表已分页，暂时无法安全验证所有别名",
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

async Task<HttpResponseMessage?> SendOrNull(HttpRequestMessage req)
{
    try { return await http.SendAsync(req); }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        return null; // реестр недоступен или не ответил за время HttpClient.Timeout
    }
}

var repoRx = new Regex(@"^[a-z0-9]+([._-][a-z0-9]+)*(/[a-z0-9]+([._-][a-z0-9]+)*)*$", RegexOptions.Compiled);
var tagRx = new Regex(@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$", RegexOptions.Compiled);
var digestRx = new Regex(@"^(sha256:[a-f0-9]{64}|sha512:[a-f0-9]{128})$", RegexOptions.Compiled);

// возвращает клон корня JSON (документ диспозится) и ссылку на следующую страницу из Link
async Task<(JsonElement? Body, string? Next)> RegistryGet(string path)
{
    using var req = new HttpRequestMessage(HttpMethod.Get, registryUrl + path);
    if (authHeader != null) req.Headers.Authorization = new("Basic", authHeader);
    using var resp = await SendOrNull(req);
    if (resp is null || !resp.IsSuccessStatusCode) return (null, null);

    JsonElement body;
    try
    {
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        body = doc.RootElement.Clone();
    }
    catch (JsonException) { return (null, null); }

    string? next = null;
    if (resp.Headers.TryGetValues("Link", out var links))
        foreach (var link in links)
            if (link.Contains("rel=\"next\""))
            {
                var a = link.IndexOf('<');
                var b = link.IndexOf('>');
                if (a >= 0 && b > a) next = link[(a + 1)..b];
            }
    return (body, next);
}

// HEAD не скачивает манифест; Status=null означает сбой сети или timeout.
async Task<(string? Digest, int? Status)> ManifestDigest(string repo, string reference)
{
    using var req = new HttpRequestMessage(HttpMethod.Head, $"{registryUrl}/v2/{repo}/manifests/{reference}");
    if (authHeader != null) req.Headers.Authorization = new("Basic", authHeader);
    req.Headers.Accept.ParseAdd("application/vnd.docker.distribution.manifest.v2+json");
    req.Headers.Accept.ParseAdd("application/vnd.docker.distribution.manifest.list.v2+json");
    req.Headers.Accept.ParseAdd("application/vnd.oci.image.manifest.v1+json");
    req.Headers.Accept.ParseAdd("application/vnd.oci.image.index.v1+json");
    using var resp = await SendOrNull(req);
    if (resp is null) return (null, null);
    if (!resp.IsSuccessStatusCode) return (null, (int)resp.StatusCode);
    var digest = resp.Headers.TryGetValues("Docker-Content-Digest", out var values) ? values.FirstOrDefault() : null;
    return (digest, (int)resp.StatusCode);
}

// Определяет digest выбранной метки и все метки с тем же digest. ErrorKey=null только при полной проверке.
async Task<(string? Digest, string[]? Aliases, int? Status, string? ErrorKey)> ResolveManifestAliases(
    string repo, string tag, CancellationToken cancellationToken)
{
    var current = await ManifestDigest(repo, tag);
    if (current.Status is null) return (null, null, null, "registryDown");
    if (current.Status == 404) return (null, null, current.Status, "manifestNotFound");
    if (current.Status is < 200 or >= 300) return (null, null, current.Status, "registryStatus");
    if (current.Digest is null) return (null, null, current.Status, "noDigest");

    var (tagsBody, next) = await RegistryGet($"/v2/{repo}/tags/list");
    if (tagsBody is null) return (null, null, null, "registryDown");
    if (next is not null) return (null, null, 409, "aliasListIncomplete");
    if (!tagsBody.Value.TryGetProperty("tags", out var tagsElement) || tagsElement.ValueKind != JsonValueKind.Array)
        return (null, null, 409, "aliasCheckFailed");

    var tags = tagsElement.EnumerateArray().Select(e => e.GetString())
        .Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).Distinct(StringComparer.Ordinal).ToArray();
    if (tags.Length == 0) return (null, null, 409, "aliasCheckFailed");

    var lookups = new (string? Digest, int? Status)[tags.Length];
    using var sem = new SemaphoreSlim(8);
    await Task.WhenAll(tags.Select(async (alias, i) =>
    {
        await sem.WaitAsync(cancellationToken);
        try { lookups[i] = await ManifestDigest(repo, alias); }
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
        "aliasListIncomplete" or "aliasCheckFailed" or "digestChanged" => 409,
        _ => 502
    };
    var text = resolved.ErrorKey == "registryStatus"
        ? Msg(ctx, resolved.ErrorKey, resolved.Status ?? 0)
        : Msg(ctx, resolved.ErrorKey);
    return Results.Json(new { error = text }, statusCode: statusCode);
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

app.MapGet("/api/catalog", async () =>
{
    // _catalog пагинирован — идём по Link: rel="next"
    var names = new List<string>();
    string? path = "/v2/_catalog?n=1000";
    while (path != null)
    {
        var (body, next) = await RegistryGet(path);
        if (body is null) return Results.StatusCode(502);
        if (body.Value.TryGetProperty("repositories", out var rs) && rs.ValueKind == JsonValueKind.Array)
            names.AddRange(rs.EnumerateArray().Select(e => e.GetString()).Where(s => s != null)!);
        path = next;
    }

    // теги — параллельно, не более 8 запросов к реестру одновременно
    var tagsByRepo = new List<string?>[names.Count];
    using var sem = new SemaphoreSlim(8);
    await Task.WhenAll(names.Select(async (name, i) =>
    {
        await sem.WaitAsync();
        try
        {
            var (tagsResp, _) = await RegistryGet($"/v2/{name}/tags/list");
            if (tagsResp is null) return; // не выдавать ошибку запроса за репозиторий без меток
            tagsByRepo[i] = tagsResp.Value.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Array
                ? t.EnumerateArray().Select(e => e.GetString()).Where(s => s != null).OrderDescending(StringComparer.Ordinal).ToList()
                : new List<string?>();
        }
        finally { sem.Release(); }
    }));
    if (tagsByRepo.Any(tags => tags is null)) return Results.StatusCode(502);

    var repos = names.Select((name, i) => new { name, tags = tagsByRepo[i] });
    return Results.Json(new { registryHost, enableDelete, language = defaultLanguage, repos });
});

// ---------- разбор tar ----------

app.MapPost("/api/inspect", async (HttpContext ctx) =>
{
    if (!ctx.Request.HasFormContentType)
        return Results.Json(new { error = Msg(ctx, "noFile") }, statusCode: 400);
    var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
    var file = form.Files["file"];
    if (file is null || file.Length == 0) return Results.Json(new { error = Msg(ctx, "noFile") }, statusCode: 400);
    try
    {
        // Kestrel уже забуферизовал тело на диск — читаем поток напрямую, без копии в RAM
        await using var fs = file.OpenReadStream();
        var head = new byte[2];
        await fs.ReadExactlyAsync(head);
        fs.Position = 0;
        var isGzip = head[0] == 0x1f && head[1] == 0x8b;
        await using var gz = isGzip ? new GZipStream(fs, CompressionMode.Decompress) : null;
        await using var tar = new TarReader(isGzip ? gz! : fs);
        TarEntry? entry;
        while ((entry = await tar.GetNextEntryAsync()) is not null)
        {
            if (entry.EntryType == TarEntryType.RegularFile && entry.Name.TrimStart('.', '/') == "manifest.json")
            {
                using var s = entry.DataStream!;
                using var doc = await JsonDocument.ParseAsync(s);
                var tags = new List<string>();
                var root = doc.RootElement;
                var items = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToList() : [root];
                foreach (var item in items)
                    if (item.TryGetProperty("RepoTags", out var rt) && rt.ValueKind == JsonValueKind.Array)
                        foreach (var tg in rt.EnumerateArray())
                            tags.Add(tg.GetString() ?? "");
                return Results.Json(new { repoTags = tags });
            }
        }
        return Results.Json(new { error = Msg(ctx, "noManifest") }, statusCode: 400);
    }
    catch (OperationCanceledException) { return Results.StatusCode(499); }
    catch (Exception ex)
    {
        return Results.Json(new { error = Msg(ctx, "badTar", ex.Message) }, statusCode: 400);
    }
}).DisableAntiforgery();

// ---------- загрузка ----------

var uploadGate = new SemaphoreSlim(1, 1); // одна загрузка за раз: tar пишется на диск целиком

app.MapPost("/api/upload", async (HttpContext ctx) =>
{
    if (!ctx.Request.HasFormContentType)
        return Results.Json(new { error = Msg(ctx, "needFileRepo") }, statusCode: 400);
    if (!await uploadGate.WaitAsync(0))
        return Results.Json(new { error = Msg(ctx, "busy") }, statusCode: 409);
    var tmp = Path.Combine(Path.GetTempPath(), "t2r-" + Guid.NewGuid() + ".tar");
    string? authFile = null;
    try
    {
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
        var file = form.Files["file"];
        var repo = form["repo"].ToString().Trim().Trim('/');
        // метки через запятую или пробел: "latest, 2026.11.25-faf0f72"
        var tags = form["tag"].ToString()
            .Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (tags.Count == 0) tags.Add("latest");
        if (file is null || file.Length == 0 || repo == "")
            return Results.Json(new { error = Msg(ctx, "needFileRepo") }, statusCode: 400);
        if (file.Length > maxUploadBytes)
            return Results.Json(new { error = Msg(ctx, "tooBig", maxUploadGb) }, statusCode: 400);
        if (!repoRx.IsMatch(repo))
            return Results.Json(new { error = Msg(ctx, "badRepo") }, statusCode: 400);
        foreach (var tag in tags)
            if (!tagRx.IsMatch(tag))
                return Results.Json(new { error = Msg(ctx, "badTag", tag) }, statusCode: 400);

        await using (var fs = File.Create(tmp)) await file.CopyToAsync(fs, ctx.RequestAborted);

        // креды — во временный authfile, а не в командную строку (видна в ps)
        if (authHeader != null)
        {
            authFile = Path.Combine(Path.GetTempPath(), "t2r-auth-" + Guid.NewGuid() + ".json");
            await File.WriteAllTextAsync(authFile, JsonSerializer.Serialize(new
            {
                auths = new Dictionary<string, object> { [registryHost] = new { auth = authHeader } }
            }));
        }

        foreach (var tag in tags)
        {
            var psi = new ProcessStartInfo
            {
                FileName = skopeoPath,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = false, // stdout skopeo идёт в лог контейнера
            };
            // skopeo также складывает большие временные файлы в /tmp, а не только в /var/tmp
            psi.ArgumentList.Add("--tmpdir");
            psi.ArgumentList.Add(Path.GetTempPath());
            psi.ArgumentList.Add("copy");
            psi.ArgumentList.Add($"--dest-tls-verify={(registryTlsVerify ? "true" : "false")}");
            if (authFile != null) { psi.ArgumentList.Add("--dest-authfile"); psi.ArgumentList.Add(authFile); }
            psi.ArgumentList.Add("docker-archive:" + tmp);
            psi.ArgumentList.Add($"docker://{registryHost}/{repo}:{tag}");
            using var p = Process.Start(psi)!;
            // читать stderr параллельно с ожиданием, иначе буфер pipe переполнится и процесс зависнет
            var errTask = p.StandardError.ReadToEndAsync();
            try
            {
                await p.WaitForExitAsync(ctx.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                throw;
            }
            var err = await errTask;
            if (p.ExitCode != 0)
                return Results.Json(new { error = $"skopeo ({repo}:{tag}): " + err[^Math.Min(err.Length, 800)..] }, statusCode: 500);
        }
        return Results.Json(new { ok = true, message = Msg(ctx, "loaded", repo, string.Join(", ", tags)) });
    }
    catch (OperationCanceledException) { return Results.StatusCode(499); }
    catch (Exception ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: 500);
    }
    finally
    {
        try { File.Delete(tmp); } catch { }
        if (authFile != null) try { File.Delete(authFile); } catch { }
        uploadGate.Release();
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
    using var resp = await SendOrNull(del);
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
