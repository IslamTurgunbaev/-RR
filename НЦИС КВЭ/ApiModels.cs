public sealed record LoginRequest(string Login, string Password, string? Challenge, string? NcalayerSignature);
public sealed record ChallengeRequest(string Login);
public sealed record ProjectRequest(
    string Name,
    string Address,
    string? Customer,
    string? Designer,
    string? Type,
    string? Stage);
public sealed record CommentRequest(
    string Text,
    string? SectionName,
    string? NormativeBasis,
    string? Category,
    string? DueDate);
public sealed record ConclusionRequest(string Text, string NcalayerSignature);
public sealed record CommentStatusRequest(string Status);
public sealed record PortalQueueRequest(string Operation, string Payload);

public sealed record UserRecord(
    long Id,
    string Login,
    string PasswordHash,
    string FullName,
    string Role,
    long OrganizationId,
    bool Active);

public sealed record ProjectRecord(
    long Id,
    string SystemId,
    string Name,
    string Address,
    string Customer,
    string Designer,
    string ExpertiseType,
    string Stage,
    long OrganizationId,
    string Status,
    string UpdatedAt,
    string Organization);

public sealed record DocumentRecord(
    long Id,
    string Title,
    string OriginalName,
    long SizeBytes,
    string Sha256,
    int Version,
    string Author,
    string UploadedAt,
    long ProjectId);

public sealed record DocumentDownloadRecord(
    long Id,
    string OriginalName,
    string StoredPath,
    long ProjectId);

public sealed record CommentRecord(
    long Id,
    string SectionName,
    string NormativeBasis,
    string Category,
    string DueDate,
    string Text,
    string Status,
    string Author,
    string CreatedAt);

public sealed record AuditRecord(
    string Time,
    string Action,
    string EntityType,
    string EntityId,
    string UserName,
    string Details);

public sealed record PortalQueueRecord(
    long Id,
    long ProjectId,
    string Operation,
    string Payload,
    string CorrelationId,
    string Status,
    int Attempts,
    string Response,
    string CreatedAt,
    string UpdatedAt);
