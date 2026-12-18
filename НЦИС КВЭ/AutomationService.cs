using System.Text;

public sealed class AutomationService : BackgroundService
{
    private readonly Database _database;
    private readonly IConfiguration _configuration;
    private readonly ILogger<AutomationService> _logger;
    private DateTime _lastDailyBackupDate = DateTime.MinValue;

    public AutomationService(Database database, IConfiguration configuration,
        ILogger<AutomationService> logger)
    {
        _database = database;
        _configuration = configuration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await ProcessPortalQueue(stoppingToken);
            CreateDailyBackup();
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ProcessPortalQueue(CancellationToken cancellationToken)
    {
        var portalUrl = _configuration["NCIS_PORTAL_API_URL"];
        if (string.IsNullOrWhiteSpace(portalUrl))
            return;

        foreach (var item in _database.GetPortalQueue(null))
        {
            if (item.Attempts >= 5)
                continue;
            if (item.Status is not ("Ожидает отправки" or "Ошибка доставки"))
                continue;

            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                using var request = new HttpRequestMessage(HttpMethod.Post, portalUrl);
                request.Content = new StringContent(item.Payload, Encoding.UTF8, "application/json");
                request.Headers.Add("X-Correlation-ID", item.CorrelationId);
                var token = _configuration["NCIS_PORTAL_API_TOKEN"];
                if (!string.IsNullOrWhiteSpace(token))
                    request.Headers.Authorization =
                        new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

                using var response = await http.SendAsync(request, cancellationToken);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                var status = response.IsSuccessStatusCode ? "Отправлено" : "Ошибка доставки";
                _database.UpdatePortalQueue(item.Id, status,
                    $"{(int)response.StatusCode}: {body[..Math.Min(body.Length, 4000)]}");
            }
            catch (Exception exception)
            {
                _database.UpdatePortalQueue(item.Id, "Ошибка доставки", exception.Message);
                _logger.LogWarning(exception, "Автоматическая отправка Портала не удалась");
            }
        }
    }

    private void CreateDailyBackup()
    {
        var now = DateTime.Now;
        if (now.Hour < 3 || now.Date == _lastDailyBackupDate)
            return;
        try
        {
            _database.CreateBackup(AppContext.BaseDirectory);
            _lastDailyBackupDate = now.Date;
            _logger.LogInformation("Автоматическая резервная копия PostgreSQL создана");
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Автоматическая резервная копия не создана");
        }
    }
}
