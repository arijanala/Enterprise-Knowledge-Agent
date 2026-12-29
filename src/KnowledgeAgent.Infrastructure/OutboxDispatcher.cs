using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Domain;
using Microsoft.Extensions.Logging;

namespace KnowledgeAgent.Infrastructure;

/// <summary>
/// Applies transactional outbox messages to the vector store. Messages are retried with
/// exponential backoff; PostgreSQL remains authoritative while the update converges.
/// </summary>
public sealed class OutboxDispatcher(
    IVectorAclWriter aclWriter,
    IVectorIndexWriter indexWriter,
    IDocumentRepository documents,
    ILogger<OutboxDispatcher> logger)
{
    public async Task DispatchAsync(OutboxMessage message, CancellationToken ct)
    {
        switch (message.Type)
        {
            case OutboxMessageType.DocumentAclUpdated:
            {
                var payload = JsonSerializer.Deserialize<DocumentAclPayload>(message.Payload, OutboxJson.Options)
                              ?? throw new InvalidOperationException("Outbox ACL payload is invalid.");
                await aclWriter.ReplaceDocumentAclAsync(payload.TenantId, payload.DocumentId, payload.Grants, ct);
                logger.LogInformation("Applied ACL outbox message for document {DocumentId}", payload.DocumentId);
                break;
            }
            case OutboxMessageType.DocumentDeleted:
            {
                var payload = JsonSerializer.Deserialize<DocumentDeletedPayload>(message.Payload, OutboxJson.Options)
                              ?? throw new InvalidOperationException("Outbox delete payload is invalid.");
                await indexWriter.DeleteDocumentAsync(payload.TenantId, payload.DocumentId, ct);
                logger.LogInformation("Applied delete outbox message for document {DocumentId}", payload.DocumentId);
                break;
            }
            case OutboxMessageType.DocumentVectorsCleanup:
            {
                var payload = JsonSerializer.Deserialize<DocumentVectorCleanupPayload>(message.Payload, OutboxJson.Options)
                              ?? throw new InvalidOperationException("Outbox cleanup payload is invalid.");
                // Cleanup is a safety net, not a blind delete: a document that became Ready again
                // after a retry owns its vectors and must keep them.
                var document = await documents.GetAsync(payload.DocumentId, payload.TenantId, ct);
                if (document is not null && document.IsRetrievable)
                {
                    logger.LogInformation("Skipped vector cleanup for document {DocumentId}; it is Ready", payload.DocumentId);
                    break;
                }

                await indexWriter.DeleteDocumentAsync(payload.TenantId, payload.DocumentId, ct);
                logger.LogInformation("Applied vector cleanup outbox message for document {DocumentId}", payload.DocumentId);
                break;
            }
            default:
                throw new InvalidOperationException($"Unknown outbox message type '{message.Type}'.");
        }
    }
}
