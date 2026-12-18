using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.LoginPath = "/login";
    });
builder.Services.AddAuthorization();
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-TOKEN";
});
builder.Services.AddSingleton(new Database(builder.Configuration.GetConnectionString("PostgreSQL")
    ?? "Host=127.0.0.1;Port=5432;Database=ncis_kve;Username=ncis;Password=ncis_local_2026"));
builder.Services.AddSingleton<CmsSignatureVerifier>();
builder.Services.AddHostedService<AutomationService>();

var app = builder.Build();

app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();

var db = app.Services.GetRequiredService<Database>();
db.Initialize();

app.MapGet("/", () => Results.File(Path.Combine(app.Environment.WebRootPath, "index.html"), "text/html"));

app.MapGet("/api/csrf", (HttpContext context, IAntiforgery antiforgery) =>
{
    var token = antiforgery.GetAndStoreTokens(context);
    return Results.Json(new { csrfToken = token.RequestToken });
}).RequireAuthorization();

app.MapPost("/api/auth/challenge", (Database database, ChallengeRequest request) =>
{
    var user = database.GetUser(request.Login);
    if (user is null)
        return Results.Json(new { error = "Пользователь не найден" }, statusCode: 404);
    var challenge = database.CreateAuthChallenge(request.Login);
    return Results.Ok(new { challenge });
});

app.MapPost("/api/login", async (HttpContext context, Database database,
    CmsSignatureVerifier verifier, LoginRequest request) =>
{
    var user = database.GetUser(request.Login);
    if (user is null || !PasswordHash.Verify(request.Password, user.PasswordHash))
        return Results.Json(new { error = "Неверный логин или пароль" }, statusCode: 401);
    if (!user.Active)
        return Results.Json(new { error = "Учётная запись деактивирована" }, statusCode: 403);
    if (string.IsNullOrWhiteSpace(request.Challenge) || string.IsNullOrWhiteSpace(request.NcalayerSignature))
        return Results.Json(new { error = "Для входа требуется подпись ЭЦП через NCALayer" }, statusCode: 401);
    if (!database.ConsumeAuthChallenge(request.Login, request.Challenge))
        return Results.Json(new { error = "Одноразовый challenge недействителен или истёк" }, statusCode: 401);
    if (!verifier.Verify(request.Challenge, request.NcalayerSignature))
        return Results.Json(new { error = "Подпись ЭЦП не прошла проверку" }, statusCode: 401);

    var claims = new[]
    {
        new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
        new Claim(ClaimTypes.Name, user.FullName),
        new Claim(ClaimTypes.Role, user.Role),
        new Claim("organization_id", user.OrganizationId.ToString())
    };
    var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
    await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
        new ClaimsPrincipal(identity));

    database.Audit(user.FullName, "Вход в Систему", "Пользователь", user.Id.ToString(), "Успешная авторизация");
    return Results.Ok(new { user = new { name = user.FullName, role = user.Role, organizationId = user.OrganizationId } });
});

app.MapPost("/api/logout", async (HttpContext context) =>
{
    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Ok(new { ok = true });
}).RequireAuthorization();

app.MapGet("/api/me", (HttpContext context) =>
{
    var name = context.User.Identity?.Name;
    var role = context.User.FindFirst(ClaimTypes.Role)?.Value;
    var organizationId = context.User.FindFirst("organization_id")?.Value;
    return Results.Ok(new { name, role, organizationId });
}).RequireAuthorization();

app.MapGet("/api/projects", (HttpContext context, Database database) =>
{
    var role = context.User.FindFirst(ClaimTypes.Role)?.Value;
    var organizationId = int.Parse(context.User.FindFirst("organization_id")!.Value);
    var projects = database.GetProjects(role == "Аудитор / контролёр" ? null : organizationId);
    return Results.Ok(projects);
}).RequireAuthorization();

app.MapPost("/api/projects", (HttpContext context, Database database, ProjectRequest request) =>
{
    var role = context.User.FindFirst(ClaimTypes.Role)?.Value;
    if (!Database.CanCreateProject(role))
        return Results.Json(new { error = "Недостаточно полномочий" }, statusCode: 403);
    if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.Address))
        return Results.Json(new { error = "Заполните обязательные поля" }, statusCode: 400);

    var organizationId = int.Parse(context.User.FindFirst("organization_id")!.Value);
    var name = context.User.Identity?.Name ?? "Система";
    var id = database.CreateProject(name, organizationId, request);
    return Results.Json(new { ok = true, projectId = id }, statusCode: 201);
}).RequireAuthorization();

app.MapPost("/api/projects/{projectId:int}/documents",
    async (HttpContext context, int projectId, Database database) =>
{
    var role = context.User.FindFirst(ClaimTypes.Role)?.Value;
    var organizationId = int.Parse(context.User.FindFirst("organization_id")!.Value);
    if (!database.HasProjectAccess(projectId, organizationId, role))
        return Results.Json(new { error = "Нет доступа" }, statusCode: 403);
    if (!context.Request.HasFormContentType)
        return Results.Json(new { error = "Файл не передан" }, statusCode: 400);

    var form = await context.Request.ReadFormAsync();
    var file = form.Files.GetFile("file");
    if (file is null || file.Length == 0)
        return Results.Json(new { error = "Файл не выбран" }, statusCode: 400);

    var suffix = Path.GetExtension(file.FileName).ToLowerInvariant();
    if (!Database.AllowedExtensions.Contains(suffix))
        return Results.Json(new { error = "Недопустимый формат файла" }, statusCode: 400);
    if (file.Length > 100 * 1024 * 1024)
        return Results.Json(new { error = "Превышен лимит файла" }, statusCode: 400);

    var directory = Path.Combine(app.Environment.ContentRootPath, "uploads", projectId.ToString());
    Directory.CreateDirectory(directory);
    var storedName = $"{Guid.NewGuid():N}{suffix}";
    var storedPath = Path.Combine(directory, storedName);
    await using (var stream = File.Create(storedPath))
        await file.CopyToAsync(stream);

    var sha256 = await Database.Sha256Async(storedPath);
    var name = context.User.Identity?.Name ?? "Система";
    var version = database.AddDocument(projectId, file.FileName, storedPath, file.Length, sha256, name);
    return Results.Ok(new { ok = true, sha256, version });
}).RequireAuthorization();

app.MapGet("/api/projects/{projectId:int}/documents", (HttpContext context, int projectId, Database database) =>
{
    var role = context.User.FindFirst(ClaimTypes.Role)?.Value;
    var organizationId = int.Parse(context.User.FindFirst("organization_id")!.Value);
    if (!database.HasProjectAccess(projectId, organizationId, role))
        return Results.Json(new { error = "Нет доступа" }, statusCode: 403);
    return Results.Ok(database.GetDocuments(projectId));
}).RequireAuthorization();

app.MapGet("/api/documents/{documentId:int}/download", (HttpContext context, int documentId, Database database) =>
{
    var role = context.User.FindFirst(ClaimTypes.Role)?.Value;
    var organizationId = int.Parse(context.User.FindFirst("organization_id")!.Value);
    var document = database.GetDocument(documentId);
    if (document is null || !database.HasProjectAccess(document.ProjectId, organizationId, role))
        return Results.Json(new { error = "Нет доступа" }, statusCode: 403);
    return Results.File(document.StoredPath, "application/octet-stream", document.OriginalName);
}).RequireAuthorization();

app.MapGet("/api/projects/{projectId:int}/comments", (HttpContext context, int projectId, Database database) =>
{
    var role = context.User.FindFirst(ClaimTypes.Role)?.Value;
    var organizationId = int.Parse(context.User.FindFirst("organization_id")!.Value);
    if (!database.HasProjectAccess(projectId, organizationId, role))
        return Results.Json(new { error = "Нет доступа" }, statusCode: 403);
    return Results.Ok(database.GetComments(projectId));
}).RequireAuthorization();

app.MapPost("/api/projects/{projectId:int}/comments",
    (HttpContext context, int projectId, Database database, CommentRequest request) =>
{
    var role = context.User.FindFirst(ClaimTypes.Role)?.Value;
    var organizationId = int.Parse(context.User.FindFirst("organization_id")!.Value);
    if (!database.HasProjectAccess(projectId, organizationId, role))
        return Results.Json(new { error = "Нет доступа" }, statusCode: 403);
    if (string.IsNullOrWhiteSpace(request.Text))
        return Results.Json(new { error = "Содержание замечания обязательно" }, statusCode: 400);
    var name = context.User.Identity?.Name ?? "Система";
    database.AddComment(projectId, request, name);
    return Results.Json(new { ok = true }, statusCode: 201);
}).RequireAuthorization();

app.MapPatch("/api/comments/{commentId:int}/status",
    (HttpContext context, int commentId, Database database, CommentStatusRequest request) =>
{
    var allowed = new HashSet<string> { "Подготовлено", "Направлено", "Ответ получен", "Принято", "Не принято", "Закрыто" };
    if (!allowed.Contains(request.Status))
        return Results.Json(new { error = "Недопустимый статус замечания" }, statusCode: 400);
    var role = context.User.FindFirst(ClaimTypes.Role)?.Value;
    var organizationId = int.Parse(context.User.FindFirst("organization_id")!.Value);
    if (!database.HasCommentAccess(commentId, organizationId, role))
        return Results.Json(new { error = "Нет доступа к замечанию" }, statusCode: 403);
    if (role is "Аудитор / контролёр")
        return Results.Json(new { error = "Аудитор не изменяет экспертное содержание" }, statusCode: 403);
    var name = context.User.Identity?.Name ?? "Система";
    database.ChangeCommentStatus(commentId, request.Status, name);
    return Results.Ok(new { ok = true });
}).RequireAuthorization();

app.MapPost("/api/projects/{projectId:int}/conclusion",
    (HttpContext context, int projectId, Database database, ConclusionRequest request) =>
{
    var role = context.User.FindFirst(ClaimTypes.Role)?.Value;
    if (role is not "Подписант / руководитель организации" and not "Руководитель экспертной группы")
        return Results.Json(new { error = "Недостаточно полномочий" }, statusCode: 403);
    if (string.IsNullOrWhiteSpace(request.Text))
        return Results.Json(new { error = "Текст заключения обязателен" }, statusCode: 400);
    if (string.IsNullOrWhiteSpace(request.NcalayerSignature))
        return Results.Json(new { error = "Нет подписи NCALayer" }, statusCode: 400);

    var organizationId = int.Parse(context.User.FindFirst("organization_id")!.Value);
    var project = database.GetProject(projectId);
    if (project is null || project.OrganizationId != organizationId)
        return Results.Json(new { error = "Нет доступа" }, statusCode: 403);
    if (database.OpenCommentCount(projectId) > 0)
        return Results.Json(new { error = "Есть незакрытые замечания" }, statusCode: 409);
    if (database.ConclusionExists(projectId))
        return Results.Json(new { error = "Заключение уже подписано" }, statusCode: 409);

    var name = context.User.Identity?.Name ?? "Система";
    database.SignConclusion(projectId, request.Text, request.NcalayerSignature, name);
    return Results.Ok(new { ok = true });
}).RequireAuthorization();

app.MapGet("/api/audit", (HttpContext context, Database database) =>
{
    if (!context.User.Identity?.IsAuthenticated == true)
        return Results.Unauthorized();
    return Results.Ok(database.GetAudit());
}).RequireAuthorization();

app.MapGet("/api/portal/queue", (HttpContext context, Database database) =>
{
    var role = context.User.FindFirst(ClaimTypes.Role)?.Value;
    var organizationId = int.Parse(context.User.FindFirst("organization_id")!.Value);
    var queue = database.GetPortalQueue(role == "Аудитор / контролёр" ? null : organizationId);
    return Results.Ok(queue);
}).RequireAuthorization();

app.MapPost("/api/projects/{projectId:int}/portal", (HttpContext context, int projectId,
    Database database, PortalQueueRequest request) =>
{
    var role = context.User.FindFirst(ClaimTypes.Role)?.Value;
    var organizationId = int.Parse(context.User.FindFirst("organization_id")!.Value);
    if (!database.HasProjectAccess(projectId, organizationId, role))
        return Results.Json(new { error = "Нет доступа" }, statusCode: 403);
    if (string.IsNullOrWhiteSpace(request.Operation) || string.IsNullOrWhiteSpace(request.Payload))
        return Results.Json(new { error = "Заполните операцию и данные Портала" }, statusCode: 400);
    var id = database.EnqueuePortal(projectId, request.Operation.Trim(), request.Payload);
    return Results.Json(new { ok = true, queueId = id }, statusCode: 201);
}).RequireAuthorization();

app.MapGet("/api/report", (HttpContext context, Database database) =>
{
    var role = context.User.FindFirst(ClaimTypes.Role)?.Value;
    var organizationId = int.Parse(context.User.FindFirst("organization_id")!.Value);
    var projects = database.GetProjects(role == "Аудитор / контролёр" ? null : organizationId);
    var report = projects
        .GroupBy(project => project.Status)
        .Select(group => new { status = group.Key, count = group.Count() });
    return Results.Ok(report);
}).RequireAuthorization();

app.MapPost("/api/portal/queue/{queueId:long}/send",
    async (HttpContext context, long queueId, Database database) =>
{
    var role = context.User.FindFirst(ClaimTypes.Role)?.Value;
    if (role is "Аудитор / контролёр")
        return Results.Json(new { error = "Аудитор не отправляет сообщения в Портал" }, statusCode: 403);
    var item = database.GetPortalQueueItem(queueId);
    if (item is null)
        return Results.NotFound(new { error = "Сообщение не найдено" });
    var organizationId = int.Parse(context.User.FindFirst("organization_id")!.Value);
    if (!database.HasProjectAccess(item.ProjectId, organizationId, role))
        return Results.Json(new { error = "Нет доступа" }, statusCode: 403);

    var portalUrl = builder.Configuration["NCIS_PORTAL_API_URL"];
    if (string.IsNullOrWhiteSpace(portalUrl))
        return Results.Json(new { error = "NCIS_PORTAL_API_URL не настроен" }, statusCode: 409);

    using var http = new HttpClient();
    var request = new HttpRequestMessage(HttpMethod.Post, portalUrl);
    request.Content = new StringContent(item.Payload, System.Text.Encoding.UTF8, "application/json");
    request.Headers.Add("X-Correlation-ID", item.CorrelationId);
    var portalToken = builder.Configuration["NCIS_PORTAL_API_TOKEN"];
    if (!string.IsNullOrWhiteSpace(portalToken))
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", portalToken);

    try
    {
        var response = await http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var status = response.IsSuccessStatusCode ? "Отправлено" : "Ошибка доставки";
        database.UpdatePortalQueue(queueId, status, $"{(int)response.StatusCode}: {body[..Math.Min(body.Length, 4000)]}");
        return Results.Ok(new { ok = response.IsSuccessStatusCode, status, httpStatus = (int)response.StatusCode,
            correlationId = item.CorrelationId });
    }
    catch (HttpRequestException exception)
    {
        database.UpdatePortalQueue(queueId, "Ошибка доставки", exception.Message);
        return Results.Json(new { ok = false, status = "Ошибка доставки", correlationId = item.CorrelationId }, statusCode: 502);
    }
}).RequireAuthorization();

app.MapPost("/api/backup", (HttpContext context, Database database) =>
{
    var role = context.User.FindFirst(ClaimTypes.Role)?.Value;
    if (role is not "Системный администратор оператора")
        return Results.Json(new { error = "Недостаточно полномочий" }, statusCode: 403);
    var backup = database.CreateBackup(app.Environment.ContentRootPath);
    return Results.Ok(new { ok = true, backup });
}).RequireAuthorization();

app.MapGet("/api/health", () => Results.Ok(new
{
    status = "ok",
    database = "connected",
    technology = "C# ASP.NET Core",
    time = DateTimeOffset.Now
}));

app.Run();
