using Microsoft.AspNetCore.Cryptography.KeyDerivation;
using Npgsql;
using System.Security.Cryptography;

public sealed class Database
{
    private readonly string _connectionString;
    private readonly Npgsql.NpgsqlConnectionStringBuilder _connectionSettings;

    public static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".dwg", ".dxf",
        ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".zip"
    };

    public Database(string connectionString)
    {
        _connectionString = connectionString;
        _connectionSettings = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
    }

    private NpgsqlConnection Open() => new(_connectionString);

    public void Initialize()
    {
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS organizations (
                id BIGSERIAL PRIMARY KEY,
                name TEXT NOT NULL UNIQUE,
                bin TEXT,
                status TEXT NOT NULL DEFAULT 'Активна'
            );
            CREATE TABLE IF NOT EXISTS users (
                id BIGSERIAL PRIMARY KEY,
                login TEXT NOT NULL UNIQUE,
                password_hash TEXT NOT NULL,
                full_name TEXT NOT NULL,
                role TEXT NOT NULL,
                organization_id BIGINT NOT NULL REFERENCES organizations(id),
                active BOOLEAN NOT NULL DEFAULT TRUE
            );
            CREATE TABLE IF NOT EXISTS projects (
                id BIGSERIAL PRIMARY KEY,
                system_id TEXT NOT NULL UNIQUE,
                name TEXT NOT NULL,
                address TEXT NOT NULL,
                customer TEXT NOT NULL,
                designer TEXT NOT NULL,
                expertise_type TEXT NOT NULL,
                stage TEXT NOT NULL,
                organization_id BIGINT NOT NULL REFERENCES organizations(id),
                status TEXT NOT NULL DEFAULT 'На регистрации',
                updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            CREATE TABLE IF NOT EXISTS documents (
                id BIGSERIAL PRIMARY KEY,
                project_id BIGINT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                title TEXT NOT NULL,
                original_name TEXT NOT NULL,
                stored_path TEXT NOT NULL,
                size_bytes BIGINT NOT NULL,
                sha256 TEXT NOT NULL,
                version INTEGER NOT NULL,
                author TEXT NOT NULL,
                uploaded_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                UNIQUE(project_id, version)
            );
            CREATE TABLE IF NOT EXISTS comments (
                id BIGSERIAL PRIMARY KEY,
                project_id BIGINT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                section_name TEXT,
                normative_basis TEXT,
                category TEXT,
                due_date TEXT,
                text TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'Подготовлено',
                author TEXT NOT NULL,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            CREATE TABLE IF NOT EXISTS conclusions (
                id BIGSERIAL PRIMARY KEY,
                project_id BIGINT NOT NULL UNIQUE REFERENCES projects(id) ON DELETE CASCADE,
                conclusion_text TEXT NOT NULL,
                signatory TEXT NOT NULL,
                ncalayer_signature TEXT NOT NULL,
                signed_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            CREATE TABLE IF NOT EXISTS audit_log (
                id BIGSERIAL PRIMARY KEY,
                time TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                action TEXT NOT NULL,
                entity_type TEXT NOT NULL,
                entity_id TEXT,
                user_name TEXT,
                details TEXT
            );
            CREATE TABLE IF NOT EXISTS portal_queue (
                id BIGSERIAL PRIMARY KEY,
                project_id BIGINT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                operation TEXT NOT NULL,
                payload TEXT NOT NULL,
                correlation_id TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'Ожидает отправки',
                attempts INTEGER NOT NULL DEFAULT 0,
                response TEXT,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            CREATE TABLE IF NOT EXISTS auth_challenges (
                id BIGSERIAL PRIMARY KEY,
                login TEXT NOT NULL,
                nonce TEXT NOT NULL,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                expires_at TIMESTAMPTZ NOT NULL,
                consumed BOOLEAN NOT NULL DEFAULT FALSE
            );
            """;
        command.ExecuteNonQuery();

        using var indexes = connection.CreateCommand();
        indexes.CommandText = """
            CREATE INDEX IF NOT EXISTS idx_projects_organization ON projects(organization_id);
            CREATE INDEX IF NOT EXISTS idx_projects_status ON projects(status);
            CREATE INDEX IF NOT EXISTS idx_documents_project ON documents(project_id);
            CREATE INDEX IF NOT EXISTS idx_comments_project ON comments(project_id);
            CREATE INDEX IF NOT EXISTS idx_comments_status ON comments(status);
            CREATE INDEX IF NOT EXISTS idx_audit_time ON audit_log(time);
            CREATE INDEX IF NOT EXISTS idx_portal_status ON portal_queue(status);
            CREATE INDEX IF NOT EXISTS idx_portal_correlation ON portal_queue(correlation_id);
            CREATE INDEX IF NOT EXISTS idx_auth_challenge ON auth_challenges(login,nonce);
            """;
        indexes.ExecuteNonQuery();

        using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM users";
        if ((long)(count.ExecuteScalar() ?? 0) == 0)
            Seed(connection);
    }

    private void Seed(NpgsqlConnection connection)
    {
        long org1 = InsertOrganization(connection, "ООО «Эксперт-Казахстан»", "000000000001");
        long org2 = InsertOrganization(connection, "АО «Капстройэкспертиза»", "000000000002");
        AddUser(connection, "admin", "admin123", "Адиль Касенов", "Руководитель экспертной группы", org1);
        AddUser(connection, "signer", "signer123", "Рустам Мусаев", "Подписант / руководитель организации", org1);
        AddUser(connection, "auditor", "auditor123", "Гульнара Ибрагимова", "Аудитор / контролёр", org2);
        AddUser(connection, "operator", "operator123", "Оператор Системы", "Системный администратор оператора", org1);

        var seed = new[]
        {
            ("КВЭ-2026-00142", "ЖК «Алатау»", "г. Алматы, ул. Аль-Фараби", "СеверСтрой", "Alatau Engineering", "Комплексная вневедомственная", "Проектная документация", org1),
            ("КВЭ-2026-00138", "Бизнес-центр «Nomad Plaza»", "г. Астана, пр. Мангилик Ел", "Nomad Development", "APM Architect", "Архитектурная", "Проектная документация", org2),
            ("КВЭ-2026-00131", "Многопрофильная больница", "г. Шымкент, мкр. Каратау", "SK Health", "Med Project", "Комплексная вневедомственная", "Рабочая документация", org1)
        };
        foreach (var item in seed)
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO projects(system_id,name,address,customer,designer,expertise_type,stage,organization_id,status)
                VALUES(@id,@name,@address,@customer,@designer,@type,@stage,@org,'На рассмотрении')
                """;
            command.Parameters.AddWithValue("id", item.Item1);
            command.Parameters.AddWithValue("name", item.Item2);
            command.Parameters.AddWithValue("address", item.Item3);
            command.Parameters.AddWithValue("customer", item.Item4);
            command.Parameters.AddWithValue("designer", item.Item5);
            command.Parameters.AddWithValue("type", item.Item6);
            command.Parameters.AddWithValue("stage", item.Item7);
            command.Parameters.AddWithValue("org", item.Item8);
            command.ExecuteNonQuery();
        }
        Audit(connection, "Система", "Инициализация Системы", "Система", "-", "Созданы тестовые организации");
    }

    private static long InsertOrganization(NpgsqlConnection connection, string name, string bin)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO organizations(name,bin) VALUES(@name,@bin) ON CONFLICT(name) DO UPDATE SET bin=EXCLUDED.bin RETURNING id";
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("bin", bin);
        return (long)command.ExecuteScalar()!;
    }

    private static void AddUser(NpgsqlConnection connection, string login, string password, string fullName, string role, long organizationId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO users(login,password_hash,full_name,role,organization_id)
            VALUES(@login,@password,@name,@role,@org)
            ON CONFLICT(login) DO NOTHING
            """;
        command.Parameters.AddWithValue("login", login);
        command.Parameters.AddWithValue("password", PasswordHash.Create(password));
        command.Parameters.AddWithValue("name", fullName);
        command.Parameters.AddWithValue("role", role);
        command.Parameters.AddWithValue("org", organizationId);
        command.ExecuteNonQuery();
    }

    public UserRecord? GetUser(string login)
    {
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,login,password_hash,full_name,role,organization_id,active FROM users WHERE login=@login";
        command.Parameters.AddWithValue("login", login);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new UserRecord(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetInt64(5), reader.GetBoolean(6))
            : null;
    }

    public string CreateAuthChallenge(string login)
    {
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO auth_challenges(login,nonce,expires_at)
            VALUES(@login,@nonce,NOW()+INTERVAL '5 minutes')
            """;
        command.Parameters.AddWithValue("login", login);
        command.Parameters.AddWithValue("nonce", nonce);
        command.ExecuteNonQuery();
        return nonce;
    }

    public bool ConsumeAuthChallenge(string login, string nonce)
    {
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE auth_challenges
            SET consumed=TRUE
            WHERE login=@login AND nonce=@nonce AND consumed=FALSE AND expires_at>NOW()
            """;
        command.Parameters.AddWithValue("login", login);
        command.Parameters.AddWithValue("nonce", nonce);
        return command.ExecuteNonQuery() == 1;
    }

    public static bool CanCreateProject(string? role) => role is
        "Системный администратор оператора" or
        "Администратор экспертной организации" or
        "Руководитель экспертной группы";

    public IReadOnlyList<ProjectRecord> GetProjects(long? organizationId)
    {
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        if (organizationId is null)
            command.CommandText = """
                SELECT p.id,p.system_id,p.name,p.address,p.customer,p.designer,p.expertise_type,p.stage,p.organization_id,p.status,p.updated_at,o.name
                FROM projects p JOIN organizations o ON o.id=p.organization_id ORDER BY p.id DESC
                """;
        else
        {
            command.CommandText = """
                SELECT p.id,p.system_id,p.name,p.address,p.customer,p.designer,p.expertise_type,p.stage,p.organization_id,p.status,p.updated_at,o.name
                FROM projects p JOIN organizations o ON o.id=p.organization_id
                WHERE p.organization_id=@org ORDER BY p.id DESC
                """;
            command.Parameters.AddWithValue("org", organizationId.Value);
        }
        var result = new List<ProjectRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(new ProjectRecord(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6),
                reader.GetString(7), reader.GetInt64(8), reader.GetString(9),
                reader.GetDateTime(10).ToString("s"), reader.GetString(11)));
        return result;
    }

    public ProjectRecord? GetProject(long id)
    {
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.id,p.system_id,p.name,p.address,p.customer,p.designer,p.expertise_type,p.stage,p.organization_id,p.status,p.updated_at,o.name
            FROM projects p JOIN organizations o ON o.id=p.organization_id WHERE p.id=@id
            """;
        command.Parameters.AddWithValue("id", id);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new ProjectRecord(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6),
                reader.GetString(7), reader.GetInt64(8), reader.GetString(9),
                reader.GetDateTime(10).ToString("s"), reader.GetString(11))
            : null;
    }

    public long CreateProject(string userName, long organizationId, ProjectRequest request)
    {
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO projects(system_id,name,address,customer,designer,expertise_type,stage,organization_id,status)
            VALUES(@id,@name,@address,@customer,@designer,@type,@stage,@org,'На регистрации') RETURNING id
            """;
        var count = Count(connection, "projects");
        command.Parameters.AddWithValue("id", $"КВЭ-{DateTime.Now.Year}-{143 + count:D5}");
        command.Parameters.AddWithValue("name", request.Name.Trim());
        command.Parameters.AddWithValue("address", request.Address.Trim());
        command.Parameters.AddWithValue("customer", request.Customer?.Trim() ?? "");
        command.Parameters.AddWithValue("designer", request.Designer?.Trim() ?? "");
        command.Parameters.AddWithValue("type", request.Type ?? "Комплексная вневедомственная");
        command.Parameters.AddWithValue("stage", request.Stage ?? "Проектная документация");
        command.Parameters.AddWithValue("org", organizationId);
        var id = (long)command.ExecuteScalar()!;
        Audit(connection, userName, "Создание проекта", "Проект", id.ToString(), request.Name);
        return id;
    }

    private static long Count(NpgsqlConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table}";
        return (long)command.ExecuteScalar()!;
    }

    public bool HasProjectAccess(long projectId, long organizationId, string? role)
    {
        if (role == "Аудитор / контролёр") return true;
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM projects WHERE id=@id AND organization_id=@org";
        command.Parameters.AddWithValue("id", projectId);
        command.Parameters.AddWithValue("org", organizationId);
        return (long)command.ExecuteScalar()! > 0;
    }

    public int AddDocument(long projectId, string originalName, string storedPath, long size, string sha256, string author)
    {
        using var connection = Open();
        connection.Open();
        using var versionCommand = connection.CreateCommand();
        versionCommand.CommandText = "SELECT COALESCE(MAX(version),0)+1 FROM documents WHERE project_id=@id";
        versionCommand.Parameters.AddWithValue("id", projectId);
        var version = Convert.ToInt32(versionCommand.ExecuteScalar());
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO documents(project_id,title,original_name,stored_path,size_bytes,sha256,version,author)
            VALUES(@project,@title,@original,@path,@size,@sha,@version,@author)
            """;
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("title", originalName);
        command.Parameters.AddWithValue("original", originalName);
        command.Parameters.AddWithValue("path", storedPath);
        command.Parameters.AddWithValue("size", size);
        command.Parameters.AddWithValue("sha", sha256);
        command.Parameters.AddWithValue("version", version);
        command.Parameters.AddWithValue("author", author);
        command.ExecuteNonQuery();
        using var status = connection.CreateCommand();
        status.CommandText = """
            UPDATE projects SET status=CASE WHEN status='На регистрации' THEN 'На рассмотрении' ELSE status END,
            updated_at=NOW() WHERE id=@id
            """;
        status.Parameters.AddWithValue("id", projectId);
        status.ExecuteNonQuery();
        Audit(connection, author, "Загрузка документа", "Документ", projectId.ToString(),
            $"{originalName}; версия {version}; SHA-256 {sha256}");
        return version;
    }

    public IReadOnlyList<DocumentRecord> GetDocuments(long projectId)
    {
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,title,original_name,size_bytes,sha256,version,author,uploaded_at FROM documents WHERE project_id=@id ORDER BY version DESC";
        command.Parameters.AddWithValue("id", projectId);
        var result = new List<DocumentRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(new DocumentRecord(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetInt64(3), reader.GetString(4), reader.GetInt32(5), reader.GetString(6),
                reader.GetDateTime(7).ToString("s"), projectId));
        return result;
    }

    public DocumentDownloadRecord? GetDocument(long documentId)
    {
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,original_name,stored_path,project_id FROM documents WHERE id=@id";
        command.Parameters.AddWithValue("id", documentId);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new DocumentDownloadRecord(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3))
            : null;
    }

    public IReadOnlyList<CommentRecord> GetComments(long projectId)
    {
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,COALESCE(section_name,''),COALESCE(normative_basis,''),COALESCE(category,''),COALESCE(due_date,''),text,status,author,created_at FROM comments WHERE project_id=@id ORDER BY id DESC";
        command.Parameters.AddWithValue("id", projectId);
        var result = new List<CommentRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(new CommentRecord(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6),
                reader.GetString(7), reader.GetDateTime(8).ToString("s")));
        return result;
    }

    public void AddComment(long projectId, CommentRequest request, string author)
    {
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO comments(project_id,section_name,normative_basis,category,due_date,text,status,author)
            VALUES(@project,@section,@basis,@category,@due,@text,'Подготовлено',@author)
            """;
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("section", request.SectionName ?? "");
        command.Parameters.AddWithValue("basis", request.NormativeBasis ?? "");
        command.Parameters.AddWithValue("category", request.Category ?? "");
        command.Parameters.AddWithValue("due", request.DueDate ?? "");
        command.Parameters.AddWithValue("text", request.Text);
        command.Parameters.AddWithValue("author", author);
        command.ExecuteNonQuery();
        Audit(connection, author, "Создание замечания", "Замечание", projectId.ToString(), request.Text);
    }

    public bool HasCommentAccess(long commentId, long organizationId, string? role)
    {
        if (role == "Аудитор / контролёр") return true;
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM comments c
            JOIN projects p ON p.id=c.project_id
            WHERE c.id=@id AND p.organization_id=@org
            """;
        command.Parameters.AddWithValue("id", commentId);
        command.Parameters.AddWithValue("org", organizationId);
        return (long)command.ExecuteScalar()! > 0;
    }

    public void ChangeCommentStatus(long commentId, string status, string userName)
    {
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE comments SET status=@status WHERE id=@id";
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("id", commentId);
        command.ExecuteNonQuery();
        Audit(connection, userName, "Изменение статуса замечания", "Замечание", commentId.ToString(), status);
    }

    public int OpenCommentCount(long projectId)
    {
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM comments WHERE project_id=@id AND status NOT IN ('Закрыто','Принято')";
        command.Parameters.AddWithValue("id", projectId);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public bool ConclusionExists(long projectId)
    {
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM conclusions WHERE project_id=@id";
        command.Parameters.AddWithValue("id", projectId);
        return (long)command.ExecuteScalar()! > 0;
    }

    public void SignConclusion(long projectId, string text, string signature, string signatory)
    {
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO conclusions(project_id,conclusion_text,signatory,ncalayer_signature)
            VALUES(@project,@text,@signatory,@signature);
            UPDATE projects SET status='Заключение готово',updated_at=NOW() WHERE id=@project;
            """;
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("text", text);
        command.Parameters.AddWithValue("signatory", signatory);
        command.Parameters.AddWithValue("signature", signature);
        command.ExecuteNonQuery();
        Audit(connection, signatory, "Подписание заключения NCALayer", "Заключение", projectId.ToString(), "Подпись сохранена");
    }

    public long EnqueuePortal(long projectId, string operation, string payload)
    {
        using var connection = Open();
        connection.Open();
        var correlationId = Guid.NewGuid().ToString();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO portal_queue(project_id,operation,payload,correlation_id,status)
            VALUES(@project,@operation,@payload,@correlation,'Ожидает отправки') RETURNING id
            """;
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("operation", operation);
        command.Parameters.AddWithValue("payload", payload);
        command.Parameters.AddWithValue("correlation", correlationId);
        var id = (long)command.ExecuteScalar()!;
        Audit(connection, "Система", "Создание сообщения Портала", "Очередь Портала", id.ToString(), correlationId);
        return id;
    }

    public IReadOnlyList<PortalQueueRecord> GetPortalQueue(long? organizationId)
    {
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        if (organizationId is null)
            command.CommandText = "SELECT id,project_id,operation,payload,correlation_id,status,attempts,COALESCE(response,''),created_at,updated_at FROM portal_queue ORDER BY id DESC";
        else
        {
            command.CommandText = """
                SELECT q.id,q.project_id,q.operation,q.payload,q.correlation_id,q.status,q.attempts,COALESCE(q.response,''),q.created_at,q.updated_at
                FROM portal_queue q JOIN projects p ON p.id=q.project_id
                WHERE p.organization_id=@org ORDER BY q.id DESC
                """;
            command.Parameters.AddWithValue("org", organizationId.Value);
        }
        var result = new List<PortalQueueRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(new PortalQueueRecord(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetInt32(6),
                reader.GetString(7), reader.GetDateTime(8).ToString("s"), reader.GetDateTime(9).ToString("s")));
        return result;
    }

    public PortalQueueRecord? GetPortalQueueItem(long id)
    {
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id,project_id,operation,payload,correlation_id,status,attempts,COALESCE(response,''),created_at,updated_at
            FROM portal_queue WHERE id=@id
            """;
        command.Parameters.AddWithValue("id", id);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new PortalQueueRecord(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetInt32(6),
                reader.GetString(7), reader.GetDateTime(8).ToString("s"), reader.GetDateTime(9).ToString("s"))
            : null;
    }

    public void UpdatePortalQueue(long id, string status, string response)
    {
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE portal_queue
            SET status=@status,response=@response,attempts=attempts+1,updated_at=NOW()
            WHERE id=@id
            """;
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("response", response);
        command.Parameters.AddWithValue("id", id);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<AuditRecord> GetAudit()
    {
        using var connection = Open();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT time,action,entity_type,COALESCE(entity_id,''),COALESCE(user_name,''),COALESCE(details,'') FROM audit_log ORDER BY id DESC LIMIT 300";
        var result = new List<AuditRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(new AuditRecord(reader.GetDateTime(0).ToString("s"), reader.GetString(1),
                reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5)));
        return result;
    }

    public string CreateBackup(string root)
    {
        var backupDirectory = Path.Combine(root, "backups");
        Directory.CreateDirectory(backupDirectory);
        var name = $"ncis-{DateTime.Now:yyyyMMdd-HHmmss}.dump";
        var path = Path.Combine(backupDirectory, name);
        var pgDump = Environment.GetEnvironmentVariable("NCIS_PG_DUMP")
            ?? @"C:\Program Files\PostgreSQL\17\bin\pg_dump.exe";
        if (!File.Exists(pgDump))
            throw new InvalidOperationException("Программа pg_dump не найдена");

        var process = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = pgDump,
                Arguments = $"--host={_connectionSettings.Host} --port={_connectionSettings.Port} --username={_connectionSettings.Username} --dbname={_connectionSettings.Database} --format=custom --file=\"{path}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        process.StartInfo.Environment["PGPASSWORD"] = _connectionSettings.Password ?? "";
        process.Start();
        process.WaitForExit(120_000);
        if (!process.HasExited)
        {
            process.Kill(true);
            throw new TimeoutException("Резервное копирование PostgreSQL превысило тайм-аут");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"pg_dump завершился с кодом {process.ExitCode}");

        using var connection = Open();
        connection.Open();
        Audit(connection, "Система", "Резервное копирование", "Система", "-", name);
        return name;
    }

    public void Audit(string userName, string action, string entityType, string entityId, string details)
    {
        using var connection = Open();
        connection.Open();
        Audit(connection, userName, action, entityType, entityId, details);
    }

    private static void Audit(NpgsqlConnection connection, string userName, string action, string entityType, string entityId, string details)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO audit_log(action,entity_type,entity_id,user_name,details)
            VALUES(@action,@type,@id,@user,@details)
            """;
        command.Parameters.AddWithValue("action", action);
        command.Parameters.AddWithValue("type", entityType);
        command.Parameters.AddWithValue("id", entityId);
        command.Parameters.AddWithValue("user", userName);
        command.Parameters.AddWithValue("details", details);
        command.ExecuteNonQuery();
    }

    public static async Task<string> Sha256Async(string path)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}

public sealed record PasswordHash
{
    public static string Create(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = KeyDerivation.Pbkdf2(password, salt, KeyDerivationPrf.HMACSHA256, 100_000, 32);
        return $"{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string password, string encoded)
    {
        var parts = encoded.Split(':');
        if (parts.Length != 2) return false;
        var salt = Convert.FromBase64String(parts[0]);
        var expected = Convert.FromBase64String(parts[1]);
        var hash = KeyDerivation.Pbkdf2(password, salt, KeyDerivationPrf.HMACSHA256, 100_000, 32);
        return CryptographicOperations.FixedTimeEquals(expected, hash);
    }
}
