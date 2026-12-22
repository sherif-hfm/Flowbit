using Microsoft.EntityFrameworkCore;
using Flowbit.Infrastructure.Entities;
using Flowbit.Service.Models;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;

namespace Flowbit.Infrastructure.Data;

public sealed class AppDbContext : DbContext
{
    /// <summary>
    /// Creates the context with EF's automatic savepoints off (PERF-01 phase 5). A save inside a
    /// transaction then sends its batches and nothing else, where EF would add a SAVEPOINT before
    /// and a RELEASE after: two round trips for each save. The savepoint also put each update
    /// under a subtransaction id, so a row the transaction had locked kept a multixact on its
    /// replaced version, whose index entries no scan marks dead until a vacuum. Every failing save
    /// ends its transaction, so the savepoint protected nothing; a save that catches a database
    /// error and goes on in the same transaction asks for one with
    /// <see cref="SaveWithSavepointAsync"/>.
    /// </summary>
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
        Database.AutoSavepointsEnabled = false;
    }

    // A NULL comparison would pass a CHECK, so the shape constraint treats one as a violation.
    internal const string CronShapeConstraintSql =
        "COALESCE((\"ScheduleKind\" = 'cron' AND btrim(\"ScheduleTimeZone\") <> '' AND \"ScheduleCalendar\" IS NULL "
        + "AND \"InstanceId\" IS NULL AND \"TokenId\" IS NULL AND \"AttachedToNodeId\" IS NULL) "
        + "OR (\"ScheduleKind\" <> 'cron' AND \"ScheduleTimeZone\" IS NULL), FALSE)";

    internal const string CronNotCompletedConstraintSql = "\"ScheduleKind\" <> 'cron' OR \"Status\" <> 'completed'";

    /// <summary>
    /// True while the open transaction is a snapshot read (<c>IUnitOfWork.BeginSnapshotReadAsync</c>).
    /// It holds no lock, so a repository must not read "a transaction is open" as "the caller
    /// locked and tracked these rows".
    /// </summary>
    internal bool InSnapshotRead { get; set; }

    /// <summary>
    /// True inside a transaction that may hold row locks: any open transaction except a snapshot
    /// read. Only there can tracked entities stand in for the stored rows.
    /// </summary>
    internal bool InLockingTransaction => Database.CurrentTransaction is not null && !InSnapshotRead;

    /// <summary>
    /// True while <see cref="ScopeConnection"/> holds the context's connection: the connection
    /// stays open across commands and transactions until the hold is released.
    /// </summary>
    internal bool HoldsConnection { get; set; }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
        optionsBuilder.AddInterceptors(HeldConnectionInterceptor.Instance);

    /// <summary>
    /// Saves inside a savepoint, for a save that catches a database error, such as a unique
    /// violation, and goes on in the same transaction. Without the savepoint PostgreSQL would mark
    /// the whole transaction failed at that statement, and the next one would get 25P02.
    /// </summary>
    internal async Task<int> SaveWithSavepointAsync(CancellationToken cancellationToken)
    {
        var savepoints = Database.AutoSavepointsEnabled;
        Database.AutoSavepointsEnabled = true;
        try
        {
            return await SaveChangesAsync(cancellationToken);
        }
        finally
        {
            Database.AutoSavepointsEnabled = savepoints;
        }
    }

    public DbSet<LocalUserEntity> LocalUsers => Set<LocalUserEntity>();
    public DbSet<UserAttributeEntity> UserAttributes => Set<UserAttributeEntity>();
    public DbSet<LocalRefreshSessionEntity> LocalRefreshSessions => Set<LocalRefreshSessionEntity>();
    public DbSet<WorkflowDefinitionEntity> WorkflowDefinitions => Set<WorkflowDefinitionEntity>();

    public DbSet<WorkflowDefinitionUserTaskConditionEntity> WorkflowDefinitionUserTaskConditions =>
        Set<WorkflowDefinitionUserTaskConditionEntity>();

    public DbSet<SharedVariableEntity> SharedVariables => Set<SharedVariableEntity>();
    public DbSet<SharedVariableRevisionEntity> SharedVariableRevisions =>
        Set<SharedVariableRevisionEntity>();
    public DbSet<SharedVariableCurrentValueEntity> SharedVariableCurrentValues =>
        Set<SharedVariableCurrentValueEntity>();
    public DbSet<SharedVariableRequestEntity> SharedVariableRequests =>
        Set<SharedVariableRequestEntity>();
    public DbSet<SharedVariableClientEntity> SharedVariableClients =>
        Set<SharedVariableClientEntity>();
    public DbSet<SharedVariableClientSecretEntity> SharedVariableClientSecrets =>
        Set<SharedVariableClientSecretEntity>();
    public DbSet<WorkflowDefinitionSharedVariableBindingEntity> WorkflowDefinitionSharedVariableBindings =>
        Set<WorkflowDefinitionSharedVariableBindingEntity>();

    public DbSet<WorkflowInstanceEntity> WorkflowInstances => Set<WorkflowInstanceEntity>();

    public DbSet<WorkflowInstanceVersionChangeEntity> WorkflowInstanceVersionChanges =>
        Set<WorkflowInstanceVersionChangeEntity>();

    public DbSet<WorkflowInstanceVersionChangeBatchEntity> WorkflowInstanceVersionChangeBatches =>
        Set<WorkflowInstanceVersionChangeBatchEntity>();

    public DbSet<WorkflowInstanceVersionChangeBatchItemEntity> WorkflowInstanceVersionChangeBatchItems =>
        Set<WorkflowInstanceVersionChangeBatchItemEntity>();

    public DbSet<AdministrativeActionBatchEntity> AdministrativeActionBatches =>
        Set<AdministrativeActionBatchEntity>();

    public DbSet<AdministrativeActionBatchItemEntity> AdministrativeActionBatchItems =>
        Set<AdministrativeActionBatchItemEntity>();

    public DbSet<InstanceVariableUpdateAuditEntity> InstanceVariableUpdates =>
        Set<InstanceVariableUpdateAuditEntity>();

    public DbSet<InstanceVariableUpdateBatchEntity> InstanceVariableUpdateBatches =>
        Set<InstanceVariableUpdateBatchEntity>();

    public DbSet<InstanceVariableUpdateBatchItemEntity> InstanceVariableUpdateBatchItems =>
        Set<InstanceVariableUpdateBatchItemEntity>();

    public DbSet<InstanceVariableUpdateBatchJobLinkEntity> InstanceVariableUpdateBatchJobLinks =>
        Set<InstanceVariableUpdateBatchJobLinkEntity>();

    public DbSet<WorkflowBusinessKeyScopeEntity> WorkflowBusinessKeyScopes => Set<WorkflowBusinessKeyScopeEntity>();

    public DbSet<WorkflowBusinessKeyClaimEntity> WorkflowBusinessKeyClaims => Set<WorkflowBusinessKeyClaimEntity>();

    public DbSet<WorkflowIdempotencyClaimEntity> WorkflowIdempotencyClaims => Set<WorkflowIdempotencyClaimEntity>();

    public DbSet<MessageDeliveryReceiptEntity> MessageDeliveryReceipts => Set<MessageDeliveryReceiptEntity>();

    public DbSet<InstanceVariableEntity> InstanceVariables => Set<InstanceVariableEntity>();

    public DbSet<InstanceVariableCurrentValueEntity> InstanceVariableCurrentValues =>
        Set<InstanceVariableCurrentValueEntity>();

    public DbSet<InstanceHistoryEntity> InstanceHistory => Set<InstanceHistoryEntity>();

    public DbSet<ExecutionTokenEntity> ExecutionTokens => Set<ExecutionTokenEntity>();

    public DbSet<NodeExecutionEntity> NodeExecutions => Set<NodeExecutionEntity>();

    public DbSet<UserTaskEntity> UserTasks => Set<UserTaskEntity>();
    public DbSet<UserTaskRolePolicyEntity> UserTaskRolePolicies => Set<UserTaskRolePolicyEntity>();
    public DbSet<MultiInstanceExecutionEntity> MultiInstanceExecutions => Set<MultiInstanceExecutionEntity>();
    public DbSet<MultiInstanceActivityItemEntity> MultiInstanceActivityItems => Set<MultiInstanceActivityItemEntity>();
    public DbSet<MultiInstanceFlowCountEntity> MultiInstanceFlowCounts => Set<MultiInstanceFlowCountEntity>();
    public DbSet<GatewayExecutionEntity> GatewayExecutions => Set<GatewayExecutionEntity>();
    public DbSet<GatewayBranchEntity> GatewayBranches => Set<GatewayBranchEntity>();
    public DbSet<ComplexGatewayStateEntity> ComplexGatewayStates => Set<ComplexGatewayStateEntity>();

    public DbSet<SequenceFlowOccurrenceEntity> SequenceFlowOccurrences => Set<SequenceFlowOccurrenceEntity>();

    public DbSet<SequenceFlowSummaryEntity> SequenceFlowSummaries => Set<SequenceFlowSummaryEntity>();

    public DbSet<WorkflowSettingEntity> WorkflowSettings => Set<WorkflowSettingEntity>();

    public DbSet<EngineSettingEntity> EngineSettings => Set<EngineSettingEntity>();

    public DbSet<BusinessCalendarEntity> BusinessCalendars => Set<BusinessCalendarEntity>();

    public DbSet<WorkflowDefinitionBusinessCalendarEntity> WorkflowDefinitionBusinessCalendars =>
        Set<WorkflowDefinitionBusinessCalendarEntity>();

    public DbSet<RetentionPolicyEntity> RetentionPolicies => Set<RetentionPolicyEntity>();
    public DbSet<RetentionCoordinatorEntity> RetentionCoordinators => Set<RetentionCoordinatorEntity>();
    public DbSet<RetentionRevisitEntity> RetentionRevisits => Set<RetentionRevisitEntity>();

    public DbSet<UserDelegationEntity> UserDelegations => Set<UserDelegationEntity>();

    public DbSet<WorkflowDelegationPolicyEntity> WorkflowDelegationPolicies =>
        Set<WorkflowDelegationPolicyEntity>();

    public DbSet<CallActivityExecutionEntity> CallActivityExecutions => Set<CallActivityExecutionEntity>();

    public DbSet<CallActivityResultEntity> CallActivityResults => Set<CallActivityResultEntity>();

    public DbSet<WorkflowDefinitionCallTargetEntity> WorkflowDefinitionCallTargets =>
        Set<WorkflowDefinitionCallTargetEntity>();

    public DbSet<WorkflowJobEntity> WorkflowJobs => Set<WorkflowJobEntity>();

    public DbSet<WorkflowJobAttemptEntity> WorkflowJobAttempts => Set<WorkflowJobAttemptEntity>();

    public DbSet<WorkflowJobSnapshotEntity> WorkflowJobSnapshots => Set<WorkflowJobSnapshotEntity>();

    public DbSet<WorkflowIncidentEntity> WorkflowIncidents => Set<WorkflowIncidentEntity>();

    public DbSet<TimerSubscriptionEntity> TimerSubscriptions => Set<TimerSubscriptionEntity>();

    public DbSet<ConditionalBoundarySubscriptionEntity> ConditionalBoundarySubscriptions =>
        Set<ConditionalBoundarySubscriptionEntity>();

    public DbSet<SignalSubscriptionEntity> SignalSubscriptions => Set<SignalSubscriptionEntity>();

    public DbSet<SignalBroadcastEntity> SignalBroadcasts => Set<SignalBroadcastEntity>();

    /// <summary>CK_signal_broadcasts_expiry, which AddSignalBroadcastExpiry adds.</summary>
    internal const string SignalBroadcastExpiryCheck =
        "\"ExpiredCount\" BETWEEN 0 AND \"SkippedCount\" "
        + "AND (\"ExpiresAt\" IS NOT NULL OR (\"ExpiredCount\" = 0 AND \"Status\" <> 'expired')) "
        + "AND (\"Status\" <> 'expired' OR \"ExpiredCount\" > 0)";

    public DbSet<SignalStartSubscriptionEntity> SignalStartSubscriptions => Set<SignalStartSubscriptionEntity>();

    public DbSet<SignalDeliveryEntity> SignalDeliveries => Set<SignalDeliveryEntity>();

    public DbSet<SignalBroadcastJobEntity> SignalBroadcastJobs => Set<SignalBroadcastJobEntity>();

    public DbSet<SignalCatalogEntryEntity> SignalCatalogEntries => Set<SignalCatalogEntryEntity>();

    public DbSet<WorkflowDefinitionSignalNameEntity> WorkflowDefinitionSignalNames =>
        Set<WorkflowDefinitionSignalNameEntity>();

    /// <summary>
    /// The shape of a delivery by kind. AddSignalStartEvents adds it NOT VALID and
    /// ValidateSignalStartConstraints validates it outside a transaction.
    /// </summary>
    internal const string SignalDeliveryKindShape =
        "\"Kind\" IN ('wait', 'start') AND ("
        + "(\"Kind\" = 'wait' AND \"SubscriptionId\" IS NOT NULL AND \"InstanceId\" IS NOT NULL "
        + "AND \"TokenId\" IS NOT NULL AND \"ActivationId\" IS NOT NULL) "
        + "OR (\"Kind\" = 'start' AND \"SubscriptionId\" IS NULL AND \"TokenId\" IS NULL "
        + "AND \"ActivationId\" IS NULL AND \"AttachedToNodeId\" IS NULL AND NOT \"CancelActivity\" "
        + "AND ((\"Status\" = 'delivered') = (\"InstanceId\" IS NOT NULL))))";

    public DbSet<LifecycleEventEntity> LifecycleEvents => Set<LifecycleEventEntity>();

    public DbSet<WebhookSubscriptionEntity> WebhookSubscriptions => Set<WebhookSubscriptionEntity>();

    public DbSet<WebhookSubscriptionRevisionEntity> WebhookSubscriptionRevisions =>
        Set<WebhookSubscriptionRevisionEntity>();

    public DbSet<WebhookSubscriptionDispatchStateEntity> WebhookSubscriptionDispatchStates =>
        Set<WebhookSubscriptionDispatchStateEntity>();

    public DbSet<WebhookSigningKeyEntity> WebhookSigningKeys => Set<WebhookSigningKeyEntity>();

    public DbSet<WebhookDeliveryEntity> WebhookDeliveries => Set<WebhookDeliveryEntity>();

    public DbSet<WebhookDeliveryAttemptEntity> WebhookDeliveryAttempts => Set<WebhookDeliveryAttemptEntity>();

    public DbSet<WebhookManagementAuditEntity> WebhookManagementAudit => Set<WebhookManagementAuditEntity>();

    public DbSet<WebhookDataProtectionKeyEntity> WebhookDataProtectionKeys =>
        Set<WebhookDataProtectionKeyEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(FlowbitDatabase.Schema);
        modelBuilder.HasPostgresExtension("citext");

        modelBuilder.Entity<LocalUserEntity>(e =>
        {
            e.ToTable("local_users"); e.HasKey(u => u.Id);
            e.Property(u => u.Username).HasColumnType("citext").HasMaxLength(300);
            e.HasIndex(u => u.Username).IsUnique();
            e.Property(u => u.RolesJson).HasColumnType("jsonb");
            e.Property(u => u.ClaimsJson).HasColumnType("jsonb");
            e.Property(u => u.AttributesJson).HasColumnType("jsonb");
            e.Property(u => u.Revision).IsConcurrencyToken();
        });
        modelBuilder.Entity<UserAttributeEntity>(e =>
        {
            e.ToTable("user_attribute_definitions"); e.HasKey(a => a.Id);
            e.Property(a => a.Key).HasColumnType("citext").HasMaxLength(100);
            e.HasIndex(a => a.Key).IsUnique();
            e.Property(a => a.ChoicesJson).HasColumnType("jsonb");
            e.Property(a => a.Revision).IsConcurrencyToken();
        });
        modelBuilder.Entity<LocalRefreshSessionEntity>(e =>
        {
            e.ToTable("local_refresh_sessions"); e.HasKey(s => s.Hash);
            e.Property(s => s.Hash).HasMaxLength(64);
            e.HasIndex(s => s.FamilyId); e.HasIndex(s => s.ExpiresAt); e.HasIndex(s => s.UserId);
            e.HasOne<LocalUserEntity>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RetentionPolicyEntity>(entity =>
        {
            entity.ToTable("retention_policies", table =>
            {
                table.HasCheckConstraint("CK_retention_policies_days", "\"RetentionDays\" IS NULL OR \"RetentionDays\" BETWEEN 1 AND 36500");
                table.HasCheckConstraint("CK_retention_policies_revision", "\"Revision\" > 0");
            });
            entity.HasKey(e => e.Category);
            entity.Property(e => e.Category).HasMaxLength(40);
            entity.Property(e => e.UpdatedBy).HasMaxLength(300);
        });
        modelBuilder.Entity<RetentionCoordinatorEntity>(entity =>
        {
            entity.ToTable("retention_coordinator", table => table.HasCheckConstraint("CK_retention_coordinator_singleton", "\"Id\" = 1"));
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.CurrentRunJson).HasColumnType("jsonb");
            entity.Property(e => e.LastRunJson).HasColumnType("jsonb");
            entity.Property(e => e.ScanPositionsJson).HasColumnType("jsonb");
            entity.Property(e => e.LeaseOwner).HasMaxLength(300);
        });
        modelBuilder.Entity<RetentionRevisitEntity>(entity =>
        {
            entity.ToTable("retention_revisits");
            entity.HasKey(e => new { e.TableName, e.InstanceId });
            entity.Property(e => e.TableName).HasMaxLength(63);
        });

        modelBuilder.Entity<WorkflowDefinitionEntity>(entity =>
        {
            entity.ToTable("workflow_definitions", table =>
            {
                table.HasCheckConstraint(
                    "CK_workflow_definitions_default_activation",
                    "(\"IsPublished\" AND \"IsDefault\" "
                    + "AND \"DefaultActivationId\" IS NOT NULL "
                    + "AND \"DefaultActivatedAt\" IS NOT NULL) OR "
                    + "((NOT \"IsPublished\" OR NOT \"IsDefault\") "
                    + "AND \"DefaultActivationId\" IS NULL "
                    + "AND \"DefaultActivatedAt\" IS NULL)");
            });
            entity.HasKey(e => e.Id);
            entity.HasAlternateKey(e => new { e.Id, e.WorkflowKey });
            entity.Property(e => e.Name).HasMaxLength(300).IsRequired();
            entity.Property(e => e.WorkflowKey).HasMaxLength(300).IsRequired().HasDefaultValue(string.Empty);
            entity.Property(e => e.Definition).HasColumnType("jsonb");
            entity.Property(e => e.IsPublished);
            entity.Property(e => e.IsDefault);
            entity.Property(e => e.DefaultActivationId);
            entity.Property(e => e.DefaultActivatedAt);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.WorkflowKey, e.Version }).IsUnique();
            // Supports the cross-version workflowKey instance search.
            entity.HasIndex(e => e.WorkflowKey);
            entity.HasIndex(e => e.Definition).HasMethod("gin");
        });

        modelBuilder.Entity<WorkflowDefinitionUserTaskConditionEntity>(entity =>
        {
            entity.ToTable("workflow_definition_user_task_conditions", table =>
            {
                table.HasCheckConstraint(
                    "CK_workflow_definition_user_task_conditions_program_version",
                    "\"ProgramVersion\" = 1");
                table.HasCheckConstraint(
                    "CK_workflow_definition_user_task_conditions_program_shape",
                    "(jsonb_typeof(\"ProgramJson\") = 'object' "
                    + "AND jsonb_typeof(\"ProgramJson\" -> 'version') = 'number' "
                    + "AND \"ProgramJson\" ->> 'version' = \"ProgramVersion\"::text "
                    + "AND jsonb_typeof(\"ProgramJson\" -> 'variables') = 'array' "
                    + "AND jsonb_array_length(\"ProgramJson\" -> 'variables') <= 8 "
                    + "AND jsonb_typeof(\"ProgramJson\" -> 'externalReferences') = 'array' "
                    + "AND jsonb_array_length(\"ProgramJson\" -> 'externalReferences') <= 16 "
                    + "AND jsonb_typeof(\"ProgramJson\" -> 'instructions') = 'array' "
                    + "AND jsonb_array_length(\"ProgramJson\" -> 'instructions') BETWEEN 1 AND 64 "
                    + "AND octet_length(\"ProgramJson\"::text) <= 32768) IS TRUE");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.NodeName).HasMaxLength(300).IsRequired();
            entity.Property(e => e.NodeExternalId).HasMaxLength(300);
            entity.Property(e => e.ProgramJson).HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.VariableNames).HasColumnType("text[]").IsRequired();
            entity.Property(e => e.ExternalReferences).HasColumnType("text[]").IsRequired();
            entity.Property(e => e.SemanticFingerprint).HasMaxLength(64).UseCollation("C").IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.WorkflowDefinitionId, e.NodeId }).IsUnique();
            entity.HasIndex(e => e.SemanticFingerprint);
            entity.HasOne(e => e.WorkflowDefinition)
                .WithMany(e => e.UserTaskInboxVisibilityConditions)
                .HasForeignKey(e => e.WorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SharedVariableEntity>(entity =>
        {
            entity.ToTable("shared_variables", table =>
            {
                table.HasCheckConstraint(
                    "CK_shared_variables_status",
                    "\"Status\" IN ('active', 'archived')");
                table.HasCheckConstraint(
                    "CK_shared_variables_revision",
                    "\"CurrentRevision\" >= 0");
                table.HasCheckConstraint(
                    "CK_shared_variables_value_revision",
                    "\"ValueRevision\" >= 0 AND \"ValueRevision\" <= \"CurrentRevision\"");
                table.HasCheckConstraint(
                    "CK_shared_variables_archive_shape",
                    "(\"Status\" = 'archived' AND \"ArchivedAt\" IS NOT NULL) OR "
                    + "(\"Status\" = 'active' AND \"ArchivedAt\" IS NULL)");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Key).HasColumnType("citext").HasMaxLength(300).IsRequired();
            entity.Property(e => e.DataType).HasMaxLength(32).IsRequired();
            entity.Property(e => e.Validation).HasMaxLength(4000);
            entity.Property(e => e.Description).HasMaxLength(1000);
            entity.Property(e => e.Status).HasMaxLength(16).IsRequired();
            entity.Property(e => e.CreatedByKind).HasMaxLength(16).IsRequired();
            entity.Property(e => e.CreatedById).HasMaxLength(300).IsRequired();
            entity.Property(e => e.UpdatedByKind).HasMaxLength(16).IsRequired();
            entity.Property(e => e.UpdatedById).HasMaxLength(300).IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => e.Key).IsUnique();
            entity.HasIndex(e => new { e.Status, e.Key });
        });

        modelBuilder.Entity<SharedVariableRevisionEntity>(entity =>
        {
            entity.ToTable("shared_variable_revisions", table =>
            {
                table.HasCheckConstraint(
                    "CK_shared_variable_revisions_operation",
                    "\"Operation\" IN ('create', 'set', 'deleteValue', 'updateDescription', 'archive', 'reactivate')");
                table.HasCheckConstraint(
                    "CK_shared_variable_revisions_value_shape",
                    "(\"HasValue\" AND \"ValueJson\" IS NOT NULL) OR "
                    + "(NOT \"HasValue\" AND \"ValueJson\" IS NULL)");
                table.HasCheckConstraint("CK_shared_variable_revisions_revision", "\"Revision\" > 0");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Operation).HasMaxLength(32).IsRequired();
            entity.Property(e => e.ValueJson).HasColumnType("jsonb");
            entity.Property(e => e.CallerKind).HasMaxLength(16).IsRequired();
            entity.Property(e => e.CallerId).HasMaxLength(300).IsRequired();
            entity.Property(e => e.Source).HasMaxLength(32).IsRequired();
            entity.Property(e => e.RequestId).HasMaxLength(300).UseCollation("C");
            entity.Property(e => e.Reason).HasMaxLength(1000);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => e.Revision).IsUnique();
            entity.HasIndex(e => new { e.SharedVariableId, e.Revision }).IsUnique();
            entity.HasAlternateKey(e => new { e.Id, e.SharedVariableId, e.Revision });
            entity.HasIndex(e => e.WorkflowDefinitionId);
            entity.HasIndex(e => e.InstanceId);
            entity.HasIndex(e => e.NodeExecutionId);
            entity.HasIndex(e => new { e.InstanceId, e.Id });
            entity.HasIndex(e => new { e.CreatedAt, e.Id }).HasFilter("\"InstanceId\" IS NULL");
            entity.HasOne(e => e.SharedVariable)
                .WithMany(e => e.Revisions)
                .HasForeignKey(e => e.SharedVariableId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.WorkflowDefinition)
                .WithMany()
                .HasForeignKey(e => e.WorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Instance)
                .WithMany()
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.NodeExecution)
                .WithMany()
                .HasForeignKey(e => e.NodeExecutionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SharedVariableCurrentValueEntity>(entity =>
        {
            entity.ToTable("shared_variable_current_values", table =>
            {
                table.HasCheckConstraint(
                    "CK_shared_variable_current_values_shape",
                    "(\"IsDeleted\" AND \"ValueJson\" IS NULL) OR "
                    + "(NOT \"IsDeleted\" AND \"ValueJson\" IS NOT NULL)");
                table.HasCheckConstraint("CK_shared_variable_current_values_revision", "\"Revision\" > 0");
            });
            entity.HasKey(e => e.SharedVariableId);
            entity.Property(e => e.ValueJson).HasColumnType("jsonb");
            entity.Property(e => e.SetAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => e.SourceRevisionId).IsUnique();
            entity.HasIndex(e => e.Revision);
            entity.HasIndex(e => e.ValueJson)
                .HasDatabaseName("IX_shared_variable_current_values_ValueJson_gin")
                .HasMethod("gin")
                .HasFilter("NOT \"IsDeleted\"");
            entity.HasOne(e => e.SharedVariable)
                .WithOne(e => e.CurrentValue)
                .HasForeignKey<SharedVariableCurrentValueEntity>(e => e.SharedVariableId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.SourceRevision)
                .WithOne(e => e.CurrentValue)
                .HasForeignKey<SharedVariableCurrentValueEntity>(e => new
                {
                    e.SourceRevisionId,
                    e.SharedVariableId,
                    e.Revision
                })
                .HasPrincipalKey<SharedVariableRevisionEntity>(e => new
                {
                    e.Id,
                    e.SharedVariableId,
                    e.Revision
                })
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SharedVariableRequestEntity>(entity =>
        {
            entity.ToTable("shared_variable_requests", table =>
            {
                table.HasCheckConstraint(
                    "CK_shared_variable_requests_hash",
                    "octet_length(\"RequestHash\") = 32");
                table.HasCheckConstraint("CK_shared_variable_requests_revision", "\"ResultRevision\" > 0");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.CallerKind).HasMaxLength(16).UseCollation("C").IsRequired();
            entity.Property(e => e.CallerId).HasMaxLength(300).UseCollation("C").IsRequired();
            entity.Property(e => e.RequestId).HasMaxLength(300).UseCollation("C").IsRequired();
            entity.Property(e => e.Operation).HasMaxLength(32).IsRequired();
            entity.Property(e => e.SharedKey).HasColumnType("citext").HasMaxLength(300).IsRequired();
            entity.Property(e => e.RequestHash).HasColumnType("bytea").IsRequired();
            entity.Property(e => e.ResponseJson).HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.CallerKind, e.CallerId, e.RequestId }).IsUnique();
            entity.HasIndex(e => new { e.SharedVariableId, e.ResultRevision });
            entity.HasOne(e => e.SharedVariable)
                .WithMany()
                .HasForeignKey(e => e.SharedVariableId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<SharedVariableRevisionEntity>()
                .WithMany()
                .HasForeignKey(e => new { e.SharedVariableId, e.ResultRevision })
                .HasPrincipalKey(e => new { e.SharedVariableId, e.Revision })
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SharedVariableClientEntity>(entity =>
        {
            entity.ToTable("shared_variable_clients", table =>
            {
                table.HasCheckConstraint(
                    "CK_shared_variable_clients_status",
                    "\"Status\" IN ('active', 'revoked')");
                table.HasCheckConstraint("CK_shared_variable_clients_revision", "\"Revision\" > 0");
                table.HasCheckConstraint(
                    "CK_shared_variable_clients_secret_version",
                    "\"ActiveSecretVersion\" > 0");
                table.HasCheckConstraint(
                    "CK_shared_variable_clients_revocation_shape",
                    "(\"Status\" = 'revoked' AND \"RevokedAt\" IS NOT NULL) OR "
                    + "(\"Status\" = 'active' AND \"RevokedAt\" IS NULL)");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.ClientId).HasMaxLength(100).UseCollation("C").IsRequired();
            entity.Property(e => e.DisplayName).HasMaxLength(300).IsRequired();
            entity.Property(e => e.Scopes).HasColumnType("text[]").IsRequired();
            entity.Property(e => e.Status).HasMaxLength(16).IsRequired();
            entity.Property(e => e.CreatedByKind).HasMaxLength(16).IsRequired();
            entity.Property(e => e.CreatedById).HasMaxLength(300).IsRequired();
            entity.Property(e => e.UpdatedByKind).HasMaxLength(16).IsRequired();
            entity.Property(e => e.UpdatedById).HasMaxLength(300).IsRequired();
            entity.Property(e => e.RevocationReason).HasMaxLength(1000);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => e.ClientId).IsUnique();
            entity.HasIndex(e => new { e.Status, e.Id });
        });

        modelBuilder.Entity<SharedVariableClientSecretEntity>(entity =>
        {
            entity.ToTable("shared_variable_client_secrets", table =>
            {
                table.HasCheckConstraint("CK_shared_variable_client_secrets_version", "\"Version\" > 0");
                table.HasCheckConstraint(
                    "CK_shared_variable_client_secrets_iterations",
                    "\"Iterations\" BETWEEN 100000 AND 2000000");
                table.HasCheckConstraint(
                    "CK_shared_variable_client_secrets_salt",
                    "octet_length(\"Salt\") >= 16");
                table.HasCheckConstraint(
                    "CK_shared_variable_client_secrets_digest",
                    "octet_length(\"Digest\") >= 32");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Algorithm).HasMaxLength(32).IsRequired();
            entity.Property(e => e.Salt).HasColumnType("bytea").IsRequired();
            entity.Property(e => e.Digest).HasColumnType("bytea").IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.ClientId, e.Version }).IsUnique();
            entity.HasOne(e => e.Client)
                .WithMany(e => e.Secrets)
                .HasForeignKey(e => e.ClientId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WorkflowDefinitionSharedVariableBindingEntity>(entity =>
        {
            entity.ToTable("workflow_definition_shared_variable_bindings", table =>
            {
                table.HasCheckConstraint(
                    "CK_workflow_definition_shared_variable_bindings_access",
                    "\"Access\" IN ('read', 'readWrite')");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Alias).HasColumnType("citext").HasMaxLength(300).IsRequired();
            entity.Property(e => e.SharedKey).HasColumnType("citext").HasMaxLength(300).IsRequired();
            entity.Property(e => e.Access).HasMaxLength(16).IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.WorkflowDefinitionId, e.Alias }).IsUnique();
            entity.HasIndex(e => new { e.WorkflowDefinitionId, e.SharedVariableId }).IsUnique();
            entity.HasIndex(e => new { e.SharedVariableId, e.WorkflowDefinitionId });
            entity.HasOne(e => e.WorkflowDefinition)
                .WithMany(e => e.SharedVariableBindings)
                .HasForeignKey(e => e.WorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.SharedVariable)
                .WithMany(e => e.DefinitionBindings)
                .HasForeignKey(e => e.SharedVariableId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WorkflowInstanceEntity>(entity =>
        {
            entity.ToTable("workflow_instances", table =>
            {
                table.HasCheckConstraint(
                    "CK_workflow_instances_retention_terminal", "\"HistoryPrunedAt\" IS NULL OR \"Status\" IN ('completed','cancelled','faulted')");
                table.HasCheckConstraint(
                    "CK_workflow_instances_call_depth",
                    $"\"CallDepth\" BETWEEN 0 AND {CallActivityConstraints.MaxSupportedDepth}");
                table.HasCheckConstraint(
                    "CK_workflow_instances_call_shape",
                    "(\"CallRootInstanceId\" IS NULL AND \"CallDepth\" = 0) OR "
                    + "(\"CallRootInstanceId\" IS NOT NULL AND \"CallDepth\" > 0)");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.CallDepth).HasDefaultValue(0);
            entity.Property(e => e.NodeActivityFromCreation).HasDefaultValue(true).HasSentinel(true);
            entity.HasIndex(e => new { e.CallRootInstanceId, e.Status })
                .HasFilter("\"CallRootInstanceId\" IS NOT NULL");
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.WorkflowKey).HasMaxLength(300).IsRequired();
            entity.Property(e => e.IdempotencyKey).HasMaxLength(300).UseCollation("C");
            entity.Property(e => e.BusinessKey).HasMaxLength(300).UseCollation("C");
            entity.Property(e => e.BusinessKeyUniqueness).HasMaxLength(32);
            entity.Property(e => e.StartedBy).HasMaxLength(300);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            // Supports the paged instance list ordered by UpdatedAt.
            entity.HasIndex(e => new { e.Status, e.UpdatedAt, e.Id });
            entity.HasIndex(e => new { e.UpdatedAt, e.Id });
            entity.HasIndex(e => new { e.CreatedAt, e.Id });
            entity.HasIndex(e => new { e.WorkflowKey, e.IdempotencyKey });
            entity.HasIndex(e => new { e.WorkflowKey, e.BusinessKey, e.Status });
            entity.HasIndex(e => new { e.FinishedAt, e.Id })
                .HasFilter("\"FinishedAt\" IS NOT NULL");
            entity.HasOne(e => e.WorkflowDefinition)
                .WithMany(e => e.Instances)
                .HasForeignKey(e => new { e.WorkflowDefinitionId, e.WorkflowKey })
                .HasPrincipalKey(e => new { e.Id, e.WorkflowKey })
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<WorkflowBusinessKeyClaimEntity>()
                .WithMany()
                .HasForeignKey(e => new { e.WorkflowKey, e.BusinessKey })
                .HasPrincipalKey(e => new { e.WorkflowKey, e.BusinessKey })
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<WorkflowIdempotencyClaimEntity>()
                .WithMany()
                .HasForeignKey(e => new { e.WorkflowKey, e.IdempotencyKey })
                .HasPrincipalKey(e => new { e.WorkflowKey, e.IdempotencyKey })
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ExecutionTokenEntity>(entity =>
        {
            entity.ToTable("execution_tokens", table =>
            {
                table.HasCheckConstraint(
                    "CK_execution_tokens_complex_gateway_registration",
                    "(\"ComplexGatewayStateId\" IS NULL AND \"ComplexGatewayCycle\" IS NULL) OR "
                    + "(\"ComplexGatewayStateId\" IS NOT NULL AND \"ComplexGatewayCycle\" IS NOT NULL "
                    + "AND \"ComplexGatewayCycle\" >= 0)");
                table.HasCheckConstraint(
                    "CK_execution_tokens_wait_shape",
                    "(\"WaitState\" IS NULL AND \"WaitingJobId\" IS NULL "
                    + "AND \"WaitingTimerSubscriptionId\" IS NULL AND \"WaitingMultiInstanceExecutionId\" IS NULL) OR "
                    + "(\"WaitState\" IS NOT NULL AND "
                    + "(\"WaitingJobId\" IS NOT NULL OR \"WaitingTimerSubscriptionId\" IS NOT NULL "
                    + "OR (\"WaitState\" = 'automaticMultiInstance' AND \"WaitingMultiInstanceExecutionId\" IS NOT NULL)))");
                table.HasCheckConstraint(
                    "CK_execution_tokens_automatic_activation_count",
                    "\"AutomaticActivationCount\" >= 0");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.NodeName).HasMaxLength(300).IsRequired();
            entity.Property(e => e.NodeExternalId).HasMaxLength(300);
            entity.Property(e => e.NodeType).HasMaxLength(64).IsRequired();
            entity.Property(e => e.FaultCode).HasMaxLength(ErrorEndConstraints.MaxCodeLength);
            entity.Property(e => e.FaultDescription).HasMaxLength(ErrorEndConstraints.MaxDescriptionLength);
            entity.Property(e => e.TerminationReason).HasMaxLength(64);
            entity.Property(e => e.ActivationId).HasDefaultValueSql("gen_random_uuid()");
            entity.Property(e => e.AutomaticActivationCount).HasDefaultValue(0);
            entity.Property(e => e.AutomaticActivationStateIds)
                .HasColumnType("bigint[]")
                .IsRequired()
                .HasDefaultValueSql("'{}'::bigint[]");
            entity.Property(e => e.WaitState).HasMaxLength(32);
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.ComplexDrainStateIds)
                .HasColumnType("bigint[]")
                .IsRequired()
                .HasDefaultValueSql("'{}'::bigint[]");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.InstanceId, e.Status });
            entity.HasIndex(e => new { e.InstanceId, e.Id }).IsDescending(false, true);
            entity.HasIndex(e => new { e.InstanceId, e.NodeId, e.Status, e.ArrivedViaFlowId, e.Id });
            entity.HasIndex(e => new { e.GatewayBranchId, e.Status })
                .HasFilter("\"GatewayBranchId\" IS NOT NULL AND \"Status\" = 'active'");
            entity.HasIndex(e => new
                {
                    e.ComplexGatewayStateId,
                    e.ComplexGatewayCycle,
                    e.Status,
                    e.ArrivedViaFlowId,
                    e.Id
                })
                .HasFilter("\"ComplexGatewayStateId\" IS NOT NULL AND \"Status\" = 'active'");
            entity.HasIndex(e => new { e.NodeId, e.Status });
            entity.HasIndex(e => new { e.NodeExternalId, e.Status });
            entity.HasIndex(e => e.ComplexDrainStateIds)
                .HasMethod("gin")
                .HasFilter("\"Status\" = 'active' AND cardinality(\"ComplexDrainStateIds\") > 0");
            entity.HasIndex(e => e.AutomaticActivationStateIds)
                .HasMethod("gin")
                .HasFilter("cardinality(\"AutomaticActivationStateIds\") > 0");
            entity.HasIndex(e => e.CurrentNodeExecutionId).IsUnique();
            entity.HasIndex(e => e.WaitingJobId)
                .HasFilter("\"WaitingJobId\" IS NOT NULL");
            entity.HasOne<MultiInstanceExecutionEntity>().WithMany()
                .HasForeignKey(e => e.WaitingMultiInstanceExecutionId).OnDelete(DeleteBehavior.NoAction);
            entity.HasIndex(e => e.WaitingTimerSubscriptionId)
                .HasFilter("\"WaitingTimerSubscriptionId\" IS NOT NULL");
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.Tokens)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.GatewayBranch)
                .WithMany(e => e.Tokens)
                .HasForeignKey(e => e.GatewayBranchId)
                .OnDelete(DeleteBehavior.NoAction);
            entity.HasOne(e => e.ComplexGatewayState)
                .WithMany(e => e.WaitingTokens)
                .HasForeignKey(e => e.ComplexGatewayStateId)
                .OnDelete(DeleteBehavior.NoAction);
            entity.HasOne(e => e.CurrentNodeExecution)
                .WithOne()
                .HasForeignKey<ExecutionTokenEntity>(e => e.CurrentNodeExecutionId)
                .OnDelete(DeleteBehavior.NoAction);
        });

        modelBuilder.Entity<NodeExecutionEntity>(entity =>
        {
            entity.ToTable("node_executions", table =>
            {
                table.HasCheckConstraint(
                    "CK_node_executions_execution_kind",
                    "\"ExecutionKind\" IN ('node', 'userTaskItem', 'automaticActivityItem')");
                table.HasCheckConstraint(
                    "CK_node_executions_status",
                    "\"Status\" IN ('pending', 'active', 'completed', 'cancelled', 'faulted', 'merged')");
                table.HasCheckConstraint(
                    "CK_node_executions_completion_reason",
                    "((\"Status\" IN ('pending', 'active') AND \"CompletionReason\" IS NULL) OR "
                    + "(\"Status\" IN ('completed', 'cancelled', 'faulted', 'merged') "
                    + "AND \"CompletionReason\" IN "
                    + "('normal', 'userAction', 'administrativeAction', 'messageDelivery', 'multiInstanceItem', "
                    + "'multiInstanceCompleted', 'multiInstanceInterrupt', 'boundaryCaught', "
                    + "'normalEnd', 'terminateEnd', 'errorEnd', 'instanceCancelled', "
                    + "'gatewayScopeCancelled', 'gatewayJoinMerged', 'parallelFork', "
                    + "'parallelJoin', 'inclusiveSplit', 'inclusiveMerge', "
                    + "'complexActivation', 'complexReset', 'scopedInterrupt', "
                    + "'scopedInterruptSkipped', 'timerFired', 'conditionalTriggered', "
                    + "'callCompleted', 'callFailed', 'signalReceived')))");
                table.HasCheckConstraint(
                    "CK_node_executions_multi_instance_shape",
                    "(\"ExecutionKind\" = 'node' AND \"MultiInstanceExecutionId\" IS NULL AND \"ItemIndex\" IS NULL AND \"AutomaticMultiInstanceItemId\" IS NULL) OR "
                    + "(\"ExecutionKind\" = 'userTaskItem' AND \"UserTaskId\" IS NOT NULL "
                    + "AND \"MultiInstanceExecutionId\" IS NOT NULL AND \"ItemIndex\" IS NOT NULL AND \"AutomaticMultiInstanceItemId\" IS NULL) OR "
                    + "(\"ExecutionKind\" = 'automaticActivityItem' AND \"UserTaskId\" IS NULL "
                    + "AND \"MultiInstanceExecutionId\" IS NOT NULL AND \"ItemIndex\" IS NOT NULL AND \"AutomaticMultiInstanceItemId\" IS NOT NULL)");
                table.HasCheckConstraint(
                    "CK_node_executions_timestamps",
                    "(\"Status\" = 'pending' AND \"StartedAt\" IS NULL AND \"CompletedAt\" IS NULL) OR "
                    + "(\"Status\" = 'active' AND \"StartedAt\" IS NOT NULL AND \"CompletedAt\" IS NULL) OR "
                    + "(\"Status\" = 'cancelled' AND \"CompletedAt\" IS NOT NULL) OR "
                    + "(\"Status\" IN ('completed', 'faulted', 'merged') "
                    + "AND \"StartedAt\" IS NOT NULL AND \"CompletedAt\" IS NOT NULL)");
                table.HasCheckConstraint(
                    "CK_node_executions_timestamp_order",
                    "(\"StartedAt\" IS NULL OR \"StartedAt\" >= \"CreatedAt\") "
                    + "AND \"UpdatedAt\" >= \"CreatedAt\" "
                    + "AND (\"CompletedAt\" IS NULL OR \"CompletedAt\" >= COALESCE(\"StartedAt\", \"CreatedAt\"))");
            });
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.WorkflowDefinitionId);
            entity.Property(e => e.NodeName).HasMaxLength(300).IsRequired();
            entity.Property(e => e.NodeExternalId).HasMaxLength(300);
            entity.Property(e => e.NodeType).HasMaxLength(64).IsRequired();
            entity.Property(e => e.ExecutionKind).HasMaxLength(32).IsRequired();
            entity.HasIndex(e => e.AutomaticMultiInstanceItemId).IsUnique()
                .HasFilter("\"AutomaticMultiInstanceItemId\" IS NOT NULL");
            entity.HasOne(e => e.AutomaticMultiInstanceItem).WithMany()
                .HasForeignKey(e => new { e.AutomaticMultiInstanceItemId, e.MultiInstanceExecutionId, e.InstanceId })
                .HasPrincipalKey(e => new { e.Id, e.MultiInstanceExecutionId, e.InstanceId })
                .OnDelete(DeleteBehavior.Restrict);
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.CompletionReason).HasMaxLength(64);
            entity.Property(e => e.NodeRolesJson).HasColumnType("jsonb");
            entity.Property(e => e.TriggeredBy).HasMaxLength(UserTaskConstraints.MaxActorNameLength);
            entity.Property(e => e.TriggeredByRolesJson).HasColumnType("jsonb");
            entity.Property(e => e.TriggeredByClaimsJson).HasColumnType("jsonb");
            entity.Property(e => e.TriggeredActingFor).HasMaxLength(UserTaskConstraints.MaxActorNameLength);
            entity.Property(e => e.CompletedBy).HasMaxLength(UserTaskConstraints.MaxActorNameLength);
            entity.Property(e => e.CompletedByRolesJson).HasColumnType("jsonb");
            entity.Property(e => e.CompletedByClaimsJson).HasColumnType("jsonb");
            entity.Property(e => e.CompletedActingFor).HasMaxLength(UserTaskConstraints.MaxActorNameLength);
            entity.Property(e => e.ErrorCode).HasMaxLength(ErrorEndConstraints.MaxCodeLength);
            entity.Property(e => e.ErrorDescription).HasMaxLength(ErrorEndConstraints.MaxDescriptionLength);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.IsCutoverSeeded).HasDefaultValue(false);
            entity.HasIndex(e => new { e.UpdatedAt, e.Id });
            entity.HasIndex(e => new { e.Status, e.UpdatedAt, e.Id });
            entity.HasIndex(e => new { e.InstanceId, e.UpdatedAt, e.Id });
            entity.HasIndex(e => new { e.InstanceId, e.Id });
            entity.HasIndex(e => new { e.CreatedAt, e.Id });
            entity.HasIndex(e => new { e.StartedAt, e.Id });
            entity.HasIndex(e => new { e.CompletedAt, e.Id });
            entity.HasIndex(e => new { e.ExecutionTokenId, e.Status });
            entity.HasIndex(e => new { e.NodeId, e.Status, e.StartedAt, e.Id });
            entity.HasIndex(e => new { e.NodeExternalId, e.Status, e.StartedAt, e.Id });
            entity.HasIndex(e => new { e.NodeType, e.Status, e.StartedAt, e.Id });
            entity.HasIndex(e => e.UserTaskId)
                .IsUnique()
                .HasFilter("\"UserTaskId\" IS NOT NULL");
            entity.HasIndex(e => new { e.MultiInstanceExecutionId, e.ItemIndex })
                .IsUnique()
                .HasFilter("\"MultiInstanceExecutionId\" IS NOT NULL AND \"ItemIndex\" IS NOT NULL");
            entity.HasIndex(e => e.EntryGatewayBranchId);
            entity.HasIndex(e => e.ExitGatewayBranchId);
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.NodeExecutions)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.WorkflowDefinition)
                .WithMany(e => e.NodeExecutions)
                .HasForeignKey(e => e.WorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.ExecutionToken)
                .WithMany(e => e.NodeExecutions)
                .HasForeignKey(e => e.ExecutionTokenId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.UserTask)
                .WithOne(e => e.NodeExecution)
                .HasForeignKey<NodeExecutionEntity>(e => e.UserTaskId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.MultiInstanceExecution)
                .WithMany(e => e.NodeExecutions)
                .HasForeignKey(e => e.MultiInstanceExecutionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.EntryGatewayBranch)
                .WithMany(e => e.EnteredNodeExecutions)
                .HasForeignKey(e => e.EntryGatewayBranchId)
                .OnDelete(DeleteBehavior.NoAction);
            entity.HasOne(e => e.ExitGatewayBranch)
                .WithMany(e => e.ExitedNodeExecutions)
                .HasForeignKey(e => e.ExitGatewayBranchId)
                .OnDelete(DeleteBehavior.NoAction);
        });

        modelBuilder.Entity<UserTaskRolePolicyEntity>(entity =>
        {
            entity.ToTable("user_task_role_policies");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Roles).HasColumnType("text[]").IsRequired();
            entity.Property(e => e.OutgoingFlowRolesJson).HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => e.InstanceId);
            entity.HasOne<WorkflowInstanceEntity>().WithMany()
                .HasForeignKey(e => e.InstanceId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<WorkflowDefinitionEntity>().WithMany()
                .HasForeignKey(e => e.WorkflowDefinitionId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<UserTaskEntity>(entity =>
        {
            entity.ToTable("user_tasks");
            // Autovacuum after dead rows reach 1% of the table, not 20% (PERF-01): the GIN index
            // IX_user_tasks_open_pool_roles keeps an entry for every task that left a pool until a
            // vacuum removes it, and every pool inbox reads those entries. LowerUserTaskVacuumThreshold
            // sets it only where the deployment has not set its own value.
            entity.HasStorageParameter("autovacuum_vacuum_scale_factor", 0.01);
            entity.HasKey(e => e.Id);
            entity.Property(e => e.NodeName).HasMaxLength(300).IsRequired();
            entity.Property(e => e.NodeExternalId).HasMaxLength(300);
            entity.Property(e => e.Roles).HasColumnType("text[]").IsRequired().HasDefaultValueSql("'{}'::text[]");
            entity.HasOne(e => e.RolePolicy).WithMany()
                .HasForeignKey(e => e.RolePolicyId).OnDelete(DeleteBehavior.Restrict);
            entity.Property(e => e.RequiresAssignment).HasDefaultValue(false);
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.ClaimedBy).HasMaxLength(UserTaskConstraints.MaxActorNameLength);
            entity.Property(e => e.Assignee).HasMaxLength(UserTaskConstraints.MaxActorNameLength);
            entity.Property(e => e.CompletedBy).HasMaxLength(UserTaskConstraints.MaxActorNameLength);
            entity.Property(e => e.CompletedByRoles).HasColumnType("text[]");
            entity.Property(e => e.CompletedActingFor).HasMaxLength(UserTaskConstraints.MaxActorNameLength);
            entity.Property(e => e.CompletionKind).HasMaxLength(64);
            entity.Property(e => e.CompletionReason).HasMaxLength(AdministrativeActionConstraints.MaxReasonLength);
            entity.Property(e => e.ItemValueJson).HasColumnType("jsonb");
            entity.Property(e => e.ResultJson).HasColumnType("jsonb");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.Status, e.UpdatedAt, e.Id });
            entity.HasIndex(e => new { e.Status, e.CreatedAt, e.Id });
            entity.HasIndex(e => new { e.Status, e.DueAt, e.Id });
            entity.HasIndex(e => new { e.InstanceId, e.Status });
            entity.HasIndex(e => new { e.InstanceId, e.Status, e.CompletedAt, e.Id });
            entity.HasIndex(e => new { e.NodeId, e.Status });
            entity.HasIndex(e => new { e.NodeExternalId, e.Status });
            entity.HasIndex(e => new { e.MultiInstanceExecutionId, e.Status, e.ItemIndex });
            entity.HasIndex(e => new { e.MultiInstanceExecutionId, e.ItemIndex }).IsUnique();
            entity.HasIndex(e => e.Roles).HasMethod("gin");
            entity.HasIndex(e => e.InboxVisibilityConditionId);
            // The inbox's selection of open pool tasks without roles, which every actor sees
            // (PERF-01). Its partner for pool tasks with roles, IX_user_tasks_open_pool_roles, is
            // a GIN index on an expression, which EF cannot express; AddInboxPoolIndexes builds
            // both concurrently.
            entity.HasIndex(e => new { e.UpdatedAt, e.Id }, "IX_user_tasks_open_pool_no_roles")
                .IsDescending(true, true)
                .HasFilter("\"Status\" = 'active' AND \"Assignee\" IS NULL AND cardinality(\"Roles\") = 0");
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.UserTasks)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Token)
                .WithMany(e => e.UserTasks)
                .HasForeignKey(e => e.TokenId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.MultiInstanceExecution)
                .WithMany(e => e.UserTasks)
                .HasForeignKey(e => e.MultiInstanceExecutionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.AdministrativeActionBatch)
                .WithMany(e => e.CompletedUserTasks)
                .HasForeignKey(e => e.AdministrativeActionBatchId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.InboxVisibilityCondition)
                .WithMany(e => e.UserTasks)
                .HasForeignKey(e => e.InboxVisibilityConditionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WorkflowBusinessKeyScopeEntity>(entity =>
        {
            entity.ToTable("workflow_business_key_scopes");
            entity.HasKey(e => e.WorkflowKey);
            entity.Property(e => e.WorkflowKey).HasMaxLength(300);
            entity.Property(e => e.ActivatedAt).HasDefaultValueSql("now()");
        });

        modelBuilder.Entity<WorkflowBusinessKeyClaimEntity>(entity =>
        {
            entity.ToTable("workflow_business_key_claims");
            entity.HasKey(e => new { e.WorkflowKey, e.BusinessKey });
            entity.Property(e => e.WorkflowKey).HasMaxLength(300);
            entity.Property(e => e.BusinessKey).HasMaxLength(300).UseCollation("C");
            entity.HasIndex(e => e.ActiveInstanceId);
            entity.HasIndex(e => e.LastInstanceId);
            entity.HasOne<WorkflowInstanceEntity>()
                .WithMany()
                .HasForeignKey(e => e.ActiveInstanceId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<WorkflowInstanceEntity>()
                .WithMany()
                .HasForeignKey(e => e.LastInstanceId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WorkflowIdempotencyClaimEntity>(entity =>
        {
            entity.ToTable("workflow_idempotency_claims");
            entity.HasKey(e => new { e.WorkflowKey, e.IdempotencyKey });
            entity.Property(e => e.WorkflowKey).HasMaxLength(300);
            entity.Property(e => e.IdempotencyKey).HasMaxLength(300).UseCollation("C");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => e.InstanceId).IsUnique();
            entity.HasOne<WorkflowInstanceEntity>()
                .WithMany()
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<MessageDeliveryReceiptEntity>(entity =>
        {
            entity.ToTable("message_delivery_receipts");
            entity.HasKey(e => new { e.InstanceId, e.IdempotencyKey });
            entity.Property(e => e.IdempotencyKey).HasMaxLength(300).UseCollation("C");
            entity.Property(e => e.CorrelationHeaderName).HasMaxLength(300).IsRequired();
            entity.Property(e => e.CredentialProofSalt).IsRequired();
            entity.Property(e => e.CredentialProofHash).IsRequired();
            entity.Property(e => e.EnvelopeProofSalt).IsRequired();
            entity.Property(e => e.EnvelopeProofHash).IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => e.WaitHistoryId).IsUnique();
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.MessageDeliveryReceipts)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.WaitHistory)
                .WithMany()
                .HasForeignKey(e => e.WaitHistoryId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<MultiInstanceExecutionEntity>(entity =>
        {
            entity.HasOne(e => e.RolePolicy).WithMany()
                .HasForeignKey(e => e.RolePolicyId).OnDelete(DeleteBehavior.Restrict);
            entity.ToTable("multi_instance_executions", table =>
            {
                table.HasCheckConstraint("CK_multi_instance_executions_activity_kind",
                    "\"ActivityKind\" IN ('userTask', 'serviceTask', 'scriptTask', 'callActivity')");
                table.HasCheckConstraint("CK_multi_instance_executions_automatic_shape",
                    "\"ActivityKind\" = 'userTask' OR (\"WorkflowDefinitionId\" IS NOT NULL AND \"ActivationId\" IS NOT NULL "
                    + "AND \"InputSnapshotId\" IS NOT NULL AND \"AggregateScope\" IS NOT NULL AND \"AggregateScope\" IN ('instance', 'shared') AND \"AggregateValueVersion\" IS NOT NULL "
                    + "AND \"EffectiveConcurrency\" IS NOT NULL AND \"EffectiveConcurrency\" BETWEEN 0 AND 1000 AND \"MaxInstances\" IS NOT NULL AND \"MaxInstances\" >= 1 "
                    + "AND \"TotalCount\" BETWEEN 0 AND \"MaxInstances\" AND \"RolePolicyId\" IS NULL AND NOT \"OnePerActor\" "
                    + "AND \"Phase\" IS NOT NULL AND \"Phase\" IN ('running', 'dispatch', 'completing', 'errorCompletion', 'settled') "
                    + "AND ((\"AggregateScope\" = 'instance' AND \"AggregateSharedKey\" IS NULL) OR (\"AggregateScope\" = 'shared' AND \"AggregateSharedKey\" IS NOT NULL)))");
                table.HasCheckConstraint("CK_multi_instance_executions_automatic_counts",
                    "\"FailedCount\" >= 0 AND \"ResultBytes\" BETWEEN 0 AND 1048576 AND \"ControlGeneration\" >= 0");
                table.HasCheckConstraint("CK_multi_instance_executions_completion_size",
                    "COALESCE(octet_length(\"CompletionJson\"::text), 0) <= 1048576");
                // Only a nonempty call body pins a target: pinned while open, released once settled.
                table.HasCheckConstraint("CK_multi_instance_executions_call_pin_shape",
                    "(\"PinnedChildDefinitionId\" IS NULL AND \"PinnedChildStartEventId\" IS NULL AND \"PinState\" IS NULL "
                    + "AND (\"ActivityKind\" <> 'callActivity' OR \"TotalCount\" = 0)) OR "
                    + "(\"ActivityKind\" = 'callActivity' AND \"TotalCount\" > 0 AND \"PinnedChildDefinitionId\" IS NOT NULL "
                    + "AND \"PinnedChildStartEventId\" IS NOT NULL AND \"PinState\" IN ('pinned', 'released') "
                    + "AND (\"PinState\" = 'pinned') = (\"Status\" = 'active'))");
            });
            entity.HasKey(e => e.Id);
            entity.HasAlternateKey(e => new { e.Id, e.InstanceId });
            entity.Property(e => e.ActivityKind).HasMaxLength(64).HasDefaultValue("userTask").IsRequired();
            entity.Property(e => e.AggregateScope).HasMaxLength(16);
            entity.Property(e => e.AggregateSharedKey).HasMaxLength(300);
            entity.Property(e => e.Phase).HasMaxLength(32);
            entity.Property(e => e.AdmissionBlockedReason).HasMaxLength(64);
            entity.Property(e => e.PinState).HasMaxLength(32);
            entity.Property(e => e.CompletionJson).HasColumnType("jsonb");
            entity.HasOne<WorkflowDefinitionEntity>().WithMany().HasForeignKey(e => e.PinnedChildDefinitionId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.InputSnapshot).WithMany().HasForeignKey(e => e.InputSnapshotId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<WorkflowDefinitionEntity>().WithMany().HasForeignKey(e => e.WorkflowDefinitionId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(e => new { e.InstanceId, e.NodeId }).IsUnique()
                .HasDatabaseName("IX_multi_instance_executions_open_automatic_node")
                .HasFilter("\"ActivityKind\" <> 'userTask' AND \"Status\" = 'active'");
            entity.HasIndex(e => new { e.TokenId, e.ActivationId }).IsUnique()
                .HasFilter("\"ActivityKind\" <> 'userTask'");
            entity.Property(e => e.Mode).HasMaxLength(32).IsRequired();
            entity.Property(e => e.Source).HasMaxLength(32).IsRequired();
            entity.Property(e => e.OnePerActor).HasDefaultValue(false);
            entity.Property(e => e.ResultVariable).HasMaxLength(300).IsRequired();
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.CompletionReason).HasMaxLength(32);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.InstanceId, e.Status });
            entity.HasIndex(e => new { e.TokenId, e.NodeId, e.Status });
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.MultiInstanceExecutions)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Token)
                .WithMany(e => e.MultiInstanceExecutions)
                .HasForeignKey(e => e.TokenId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<MultiInstanceActivityItemEntity>(entity =>
        {
            entity.ToTable("multi_instance_activity_items", table =>
            {
                table.HasCheckConstraint("CK_multi_instance_activity_items_index", "\"ItemIndex\" >= 0");
                table.HasCheckConstraint("CK_multi_instance_activity_items_status",
                    "\"Status\" IN ('pending', 'active', 'completed', 'failed', 'cancelled')");
                table.HasCheckConstraint("CK_multi_instance_activity_items_phase",
                    "\"Phase\" IN ('execution', 'publication', 'settled')");
                table.HasCheckConstraint("CK_multi_instance_activity_items_size",
                    "COALESCE(octet_length(\"StagedInputJson\"::text), 0) + COALESCE(octet_length(\"CandidateJson\"::text), 0) <= 1048576 "
                    + "AND COALESCE(octet_length(\"ResultJson\"::text), 0) <= 1048576");
                table.HasCheckConstraint("CK_multi_instance_activity_items_timestamps",
                    "(\"Status\" = 'pending' AND \"StartedAt\" IS NULL AND \"CompletedAt\" IS NULL) OR "
                    + "(\"Status\" = 'active' AND \"StartedAt\" IS NOT NULL AND \"CompletedAt\" IS NULL) OR "
                    + "(\"Status\" IN ('completed', 'failed', 'cancelled') AND \"CompletedAt\" IS NOT NULL)");
            });
            entity.HasKey(e => e.Id);
            entity.HasAlternateKey(e => new { e.Id, e.MultiInstanceExecutionId, e.InstanceId });
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.Phase).HasMaxLength(32).IsRequired();
            entity.Property(e => e.StagedInputJson).HasColumnType("jsonb");
            entity.Property(e => e.CandidateJson).HasColumnType("jsonb");
            entity.Property(e => e.ResultJson).HasColumnType("jsonb");
            entity.Property(e => e.SharedWriteCorrelationsJson).HasColumnType("jsonb");
            entity.Property(e => e.ErrorCode).HasMaxLength(100);
            entity.Property(e => e.ErrorDescription).HasMaxLength(1000);
            entity.HasIndex(e => new { e.MultiInstanceExecutionId, e.ItemIndex }).IsUnique();
            entity.HasIndex(e => new { e.MultiInstanceExecutionId, e.Status, e.ItemIndex });
            entity.HasOne(e => e.Execution).WithMany(e => e.ActivityItems)
                .HasForeignKey(e => new { e.MultiInstanceExecutionId, e.InstanceId })
                .HasPrincipalKey(e => new { e.Id, e.InstanceId }).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MultiInstanceFlowCountEntity>(entity =>
        {
            entity.ToTable("multi_instance_flow_counts");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.ExecutionId, e.FlowId }).IsUnique();
            entity.HasOne(e => e.Execution)
                .WithMany(e => e.FlowCounts)
                .HasForeignKey(e => e.ExecutionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<GatewayExecutionEntity>(entity =>
        {
            entity.ToTable("gateway_executions", table =>
            {
                table.HasCheckConstraint(
                    "CK_gateway_executions_gateway_type",
                    "\"GatewayType\" IN ('parallelGateway', 'inclusiveGateway', 'complexGateway')");
                table.HasCheckConstraint(
                    "CK_gateway_executions_direction",
                    "\"Direction\" IN ('split', 'merge')");
                table.HasCheckConstraint(
                    "CK_gateway_executions_status",
                    "\"Status\" IN ('active', 'joined', 'completed', 'interrupted', 'cancelled')");
                table.HasCheckConstraint(
                    "CK_gateway_executions_phase_cycle",
                    "(\"GatewayType\" = 'complexGateway' "
                    + "AND \"Phase\" IN ('start', 'reset') AND \"Cycle\" IS NOT NULL AND \"Cycle\" >= 0) OR "
                    + "(\"GatewayType\" <> 'complexGateway' AND \"Phase\" IS NULL AND \"Cycle\" IS NULL)");
                table.HasCheckConstraint(
                    "CK_gateway_executions_selected_flows",
                    "cardinality(\"SelectedFlowIds\") >= 1 OR "
                    + "(\"GatewayType\" = 'complexGateway' AND \"Phase\" = 'reset')");
                table.HasCheckConstraint(
                    "CK_gateway_executions_completed_at",
                    "(\"Status\" = 'active' AND \"CompletedAt\" IS NULL) OR "
                    + "(\"Status\" <> 'active' AND \"CompletedAt\" IS NOT NULL)");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.GatewayType).HasMaxLength(32).IsRequired();
            entity.Property(e => e.Direction).HasMaxLength(16).IsRequired();
            entity.Property(e => e.Phase).HasMaxLength(32);
            entity.Property(e => e.SelectedFlowIds)
                .HasColumnType("integer[]")
                .IsRequired()
                .HasDefaultValueSql("'{}'::integer[]");
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.CompletionReason).HasMaxLength(64);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.InstanceId, e.Status })
                .HasFilter("\"Status\" = 'active'");
            entity.HasIndex(e => new { e.InstanceId, e.GatewayNodeId, e.Status })
                .HasFilter("\"Status\" = 'active'");
            entity.HasIndex(e => new { e.ParentBranchId, e.Status })
                .HasFilter("\"Status\" = 'active'");
            // Every gateway execution of an instance, finished ones included: routing and instance
            // detail read them all, and the cascade from workflow_instances finds them by it. EF adds
            // no index of its own for the foreign key, because the partial ones above start with it.
            // AddGatewayExecutionInstanceIndex builds it concurrently (PERF-01).
            entity.HasIndex(e => e.InstanceId)
                .HasDatabaseName("IX_gateway_executions_InstanceId");
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.GatewayExecutions)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.ParentBranch)
                .WithMany(e => e.ChildExecutions)
                .HasForeignKey(e => e.ParentBranchId)
                .OnDelete(DeleteBehavior.NoAction);
            entity.HasOne(e => e.InterruptingToken)
                .WithMany(e => e.InterruptedGatewayExecutions)
                .HasForeignKey(e => e.InterruptingTokenId)
                .OnDelete(DeleteBehavior.NoAction);
        });

        modelBuilder.Entity<GatewayBranchEntity>(entity =>
        {
            entity.ToTable("gateway_branches", table =>
            {
                table.HasCheckConstraint(
                    "CK_gateway_branches_status",
                    "\"Status\" IN ('active', 'merged', 'completed', 'interrupted', 'cancelled')");
                table.HasCheckConstraint(
                    "CK_gateway_branches_ordinal",
                    "\"Ordinal\" >= 0");
                table.HasCheckConstraint(
                    "CK_gateway_branches_completed_at",
                    "(\"Status\" = 'active' AND \"CompletedAt\" IS NULL) OR "
                    + "(\"Status\" <> 'active' AND \"CompletedAt\" IS NOT NULL)");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.ExecutionId, e.Status })
                .HasFilter("\"Status\" = 'active'");
            entity.HasIndex(e => new { e.ExecutionId, e.OriginatingFlowId }).IsUnique();
            entity.HasIndex(e => new { e.ExecutionId, e.Ordinal }).IsUnique();
            entity.HasOne(e => e.Execution)
                .WithMany(e => e.Branches)
                .HasForeignKey(e => e.ExecutionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ComplexGatewayStateEntity>(entity =>
        {
            entity.ToTable("complex_gateway_states", table =>
            {
                table.HasCheckConstraint(
                    "CK_complex_gateway_states_phase",
                    "\"Phase\" IN ('waitingForStart', 'waitingForReset', 'interruptedDraining')");
                table.HasCheckConstraint(
                    "CK_complex_gateway_states_cycle",
                    "\"Cycle\" >= 0");
                table.HasCheckConstraint(
                    "CK_complex_gateway_states_draining_tokens",
                    "\"Phase\" = 'interruptedDraining' OR cardinality(\"DrainingTokenIds\") = 0");
                table.HasCheckConstraint(
                    "CK_complex_gateway_states_activation_drain_states",
                    "\"Phase\" <> 'waitingForStart' OR cardinality(\"ActivationDrainStateIds\") = 0");
                table.HasCheckConstraint(
                    "CK_complex_gateway_states_automatic_activation_count",
                    "\"AutomaticActivationCount\" >= 0");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.AutomaticActivationCount).HasDefaultValue(0);
            entity.Property(e => e.Phase).HasMaxLength(32).IsRequired();
            entity.Property(e => e.ContributingFlowIds)
                .HasColumnType("integer[]")
                .IsRequired()
                .HasDefaultValueSql("'{}'::integer[]");
            entity.Property(e => e.RemainingFlowIds)
                .HasColumnType("integer[]")
                .IsRequired()
                .HasDefaultValueSql("'{}'::integer[]");
            entity.Property(e => e.DrainingTokenIds)
                .HasColumnType("bigint[]")
                .IsRequired()
                .HasDefaultValueSql("'{}'::bigint[]");
            entity.Property(e => e.ActivationDrainStateIds)
                .HasColumnType("bigint[]")
                .IsRequired()
                .HasDefaultValueSql("'{}'::bigint[]");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.InstanceId, e.GatewayNodeId }).IsUnique();
            entity.HasIndex(e => new { e.InstanceId, e.Phase })
                .HasFilter("\"Phase\" <> 'waitingForStart'");
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.ComplexGatewayStates)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.ActiveExecution)
                .WithMany(e => e.ActiveComplexStates)
                .HasForeignKey(e => e.ActiveExecutionId)
                .OnDelete(DeleteBehavior.NoAction);
        });

        modelBuilder.Entity<SequenceFlowOccurrenceEntity>(entity =>
        {
            entity.ToTable("sequence_flow_occurrences", table =>
            {
                table.HasCheckConstraint(
                    "CK_sequence_flow_occurrences_action_or_traversal",
                    "\"IsAction\" OR \"IsTraversal\"");
                table.HasCheckConstraint(
                    "CK_sequence_flow_occurrences_administrative_action",
                    "COALESCE(((\"Kind\" <> 'administrativeAction' AND \"AdministrativeActionJson\" IS NULL) OR "
                    + "(\"Kind\" = 'administrativeAction' "
                    + "AND jsonb_typeof(\"AdministrativeActionJson\") = 'object' "
                    + "AND jsonb_typeof(\"AdministrativeActionJson\" -> 'batchId') = 'number' "
                    + "AND (\"AdministrativeActionJson\" ->> 'batchId')::bigint > 0 "
                    + "AND jsonb_typeof(\"AdministrativeActionJson\" -> 'workflowDefinitionId') = 'number' "
                    + "AND (\"AdministrativeActionJson\" ->> 'workflowDefinitionId')::bigint = \"WorkflowDefinitionId\" "
                    + "AND jsonb_typeof(\"AdministrativeActionJson\" -> 'flowId') = 'number' "
                    + "AND (\"AdministrativeActionJson\" ->> 'flowId')::integer = \"SequenceFlowId\" "
                    + "AND ((\"AdministrativeActionJson\" ->> 'actionKind' = 'directFlow' "
                    + "AND \"AdministrativeActionJson\" ->> 'boundaryNodeId' IS NULL "
                    + "AND \"AdministrativeActionJson\" ->> 'timerSubscriptionId' IS NULL "
                    + "AND (\"AdministrativeActionJson\" ->> 'multiInstanceMode' IS NULL "
                    + "OR \"AdministrativeActionJson\" ->> 'multiInstanceMode' IN ('forceParent', 'completeAllChildren'))) "
                    + "OR (\"AdministrativeActionJson\" ->> 'actionKind' = 'timerBoundary' "
                    + "AND jsonb_typeof(\"AdministrativeActionJson\" -> 'boundaryNodeId') = 'number' "
                    + "AND (\"AdministrativeActionJson\" ->> 'boundaryNodeId')::integer > 0 "
                    + "AND jsonb_typeof(\"AdministrativeActionJson\" -> 'timerSubscriptionId') = 'number' "
                    + "AND (\"AdministrativeActionJson\" ->> 'timerSubscriptionId')::bigint > 0 "
                    + "AND \"AdministrativeActionJson\" ->> 'multiInstanceMode' IS NULL))))"
                    + ", FALSE)");
            });
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.WorkflowDefinitionId);
            entity.Property(e => e.Kind).HasMaxLength(32).IsRequired();
            entity.Property(e => e.User).HasMaxLength(300);
            entity.Property(e => e.UserRoles).HasColumnType("text[]").IsRequired().HasDefaultValueSql("'{}'::text[]");
            entity.Property(e => e.ActingFor).HasMaxLength(UserTaskConstraints.MaxActorNameLength);
            entity.Property(e => e.ValuesJson).HasColumnType("jsonb");
            entity.Property(e => e.SharedVariableWritesJson).HasColumnType("jsonb");
            entity.Property(e => e.AdministrativeActionJson).HasColumnType("jsonb");
            entity.Property(e => e.OccurredAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.InstanceId, e.SequenceFlowId, e.Id })
                .IsDescending(false, false, true);
            entity.HasIndex(e => new { e.InstanceId, e.Id });
            entity.HasIndex(e => e.UserTaskId)
                .IsUnique()
                .HasFilter("\"UserTaskId\" IS NOT NULL AND \"IsAction\"");
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.SequenceFlowOccurrences)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.WorkflowDefinition)
                .WithMany(e => e.SequenceFlowOccurrences)
                .HasForeignKey(e => e.WorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SequenceFlowSummaryEntity>(entity =>
        {
            entity.ToTable("sequence_flow_summaries");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.LastActionUser).HasMaxLength(300);
            entity.Property(e => e.LastActionUserRoles).HasColumnType("text[]").IsRequired().HasDefaultValueSql("'{}'::text[]");
            entity.Property(e => e.LastActionActingFor).HasMaxLength(UserTaskConstraints.MaxActorNameLength);
            entity.Property(e => e.LastActionKind).HasMaxLength(32);
            entity.Property(e => e.LastActionValuesJson).HasColumnType("jsonb");
            entity.Property(e => e.LastActionSharedVariableWritesJson).HasColumnType("jsonb");
            entity.Property(e => e.LastActionAdministrativeActionJson).HasColumnType("jsonb");
            entity.Property(e => e.LastTraversalUser).HasMaxLength(300);
            entity.Property(e => e.LastTraversalUserRoles).HasColumnType("text[]").IsRequired().HasDefaultValueSql("'{}'::text[]");
            entity.Property(e => e.LastTraversalActingFor).HasMaxLength(UserTaskConstraints.MaxActorNameLength);
            entity.Property(e => e.LastTraversalKind).HasMaxLength(32);
            entity.Property(e => e.LastTraversalValuesJson).HasColumnType("jsonb");
            entity.Property(e => e.LastTraversalSharedVariableWritesJson).HasColumnType("jsonb");
            entity.Property(e => e.LastTraversalAdministrativeActionJson).HasColumnType("jsonb");
            entity.HasIndex(e => new { e.InstanceId, e.SequenceFlowId }).IsUnique();
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.SequenceFlowSummaries)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<InstanceVariableEntity>(entity =>
        {
            entity.ToTable("instance_variables");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.VariableName).HasMaxLength(300).IsRequired();
            entity.Property(e => e.ValueJson).HasColumnType("jsonb");
            entity.Property(e => e.SetBy).HasMaxLength(300);
            entity.Property(e => e.ActingFor).HasMaxLength(UserTaskConstraints.MaxActorNameLength);
            entity.Property(e => e.SetAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.InstanceId, e.VariableName, e.Id })
                .IsDescending(false, false, true);
            entity.HasIndex(e => new { e.InstanceId, e.Id });
            // Leads with VariableName to support value lookups in the variable search.
            entity.HasIndex(e => new { e.VariableName, e.InstanceId });
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.Variables)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(e => e.NodeExecutionId);
            entity.HasOne(e => e.NodeExecution)
                .WithMany()
                .HasForeignKey(e => e.NodeExecutionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(e => new { e.InstanceVariableUpdateAuditId, e.InstanceId })
                .HasFilter("\"InstanceVariableUpdateAuditId\" IS NOT NULL");
            // A history row may only reference an administrative update owned by
            // the same workflow instance. The composite principal key is
            // intentionally redundant with the audit PK so PostgreSQL can enforce
            // that cross-table ownership invariant.
            entity.HasOne(e => e.InstanceVariableUpdateAudit)
                .WithMany(e => e.Variables)
                .HasForeignKey(e => new
                {
                    e.InstanceVariableUpdateAuditId,
                    e.InstanceId
                })
                .HasPrincipalKey(e => new { e.Id, e.InstanceId })
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<InstanceVariableCurrentValueEntity>(entity =>
        {
            entity.ToTable("instance_variable_current_values");
            entity.HasKey(e => new { e.InstanceId, e.VariableName });
            entity.Property(e => e.VariableName).HasMaxLength(300).IsRequired();
            entity.Property(e => e.ValueJson).HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.SetAt).IsRequired();
            entity.HasIndex(e => new { e.VariableName, e.InstanceId });
            entity.HasIndex(e => e.ValueJson)
                .HasDatabaseName("IX_instance_variable_current_values_ValueJson_gin")
                .HasMethod("gin");
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.CurrentVariableValues)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<InstanceHistoryEntity>(entity =>
        {
            entity.ToTable("instance_history");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.WorkflowDefinitionId);
            entity.Property(e => e.Payload).HasColumnType("jsonb");
            entity.Property(e => e.ActorClaimsJson).HasColumnType("jsonb");
            entity.Property(e => e.SharedVariableWritesJson).HasColumnType("jsonb");
            entity.Property(e => e.PerformedBy).HasMaxLength(300);
            entity.Property(e => e.ActingFor).HasMaxLength(UserTaskConstraints.MaxActorNameLength);
            entity.Property(e => e.Note).HasMaxLength(1000);
            entity.Property(e => e.Reason).HasMaxLength(AdministrativeActionConstraints.MaxReasonLength);
            entity.Property(e => e.PerformedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => e.InstanceId);
            entity.HasIndex(e => new { e.InstanceId, e.TokenId, e.ToStepId, e.Id })
                .IsDescending(false, false, false, true);
            entity.HasIndex(e => new { e.InstanceId, e.Id });
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.History)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.WorkflowDefinition)
                .WithMany(e => e.InstanceHistory)
                .HasForeignKey(e => e.WorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.AdministrativeActionBatch)
                .WithMany(e => e.InstanceHistory)
                .HasForeignKey(e => e.AdministrativeActionBatchId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WorkflowInstanceVersionChangeEntity>(entity =>
        {
            entity.ToTable("workflow_instance_version_changes", table =>
            {
                table.HasCheckConstraint(
                    "CK_workflow_instance_version_changes_batch_correlation",
                    "(\"BatchId\" IS NULL AND \"BatchItemId\" IS NULL) OR "
                    + "(\"BatchId\" IS NOT NULL AND \"BatchItemId\" IS NOT NULL)");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.ChangedBy).HasMaxLength(UserTaskConstraints.MaxActorNameLength);
            entity.Property(e => e.ChangedByRolesJson)
                .HasColumnType("jsonb")
                .IsRequired()
                .HasDefaultValueSql("'[]'::jsonb");
            entity.Property(e => e.Reason).HasMaxLength(1000).IsRequired();
            entity.Property(e => e.ChangedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.InstanceId, e.ChangedAt, e.Id });
            entity.HasIndex(e => new { e.InstanceId, e.Id });
            entity.HasIndex(e => e.SourceWorkflowDefinitionId);
            entity.HasIndex(e => e.TargetWorkflowDefinitionId);
            entity.HasIndex(e => e.BatchId);
            entity.HasIndex(e => e.BatchItemId)
                .IsUnique()
                .HasFilter("\"BatchItemId\" IS NOT NULL");
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.VersionChanges)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.SourceWorkflowDefinition)
                .WithMany(e => e.SourceVersionChanges)
                .HasForeignKey(e => e.SourceWorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.TargetWorkflowDefinition)
                .WithMany(e => e.TargetVersionChanges)
                .HasForeignKey(e => e.TargetWorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Batch)
                .WithMany(e => e.VersionChanges)
                .HasForeignKey(e => e.BatchId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.BatchItem)
                .WithOne(e => e.VersionChange)
                .HasForeignKey<WorkflowInstanceVersionChangeEntity>(e => e.BatchItemId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WorkflowInstanceVersionChangeBatchEntity>(entity =>
        {
            entity.ToTable("workflow_instance_version_change_batches", table =>
            {
                table.HasCheckConstraint(
                    "CK_workflow_instance_version_change_batches_status",
                    "\"Status\" IN ('preparing', 'ready', 'queued', 'running', "
                    + "'completed', 'completedWithIssues', 'cancelled', 'failed')");
                table.HasCheckConstraint(
                    "CK_workflow_instance_version_change_batches_counts",
                    "\"TotalItemCount\" >= 0 AND \"TotalItemCount\" <= 10000 "
                    + "AND \"EligibleItemCount\" >= 0 AND \"IneligibleItemCount\" >= 0 "
                    + "AND \"BlockedItemCount\" >= 0 "
                    + "AND \"BlockedItemCount\" <= \"IneligibleItemCount\" "
                    + "AND \"WarningItemCount\" >= 0 AND \"StaleItemCount\" >= 0 "
                    + "AND \"StaleItemCount\" <= \"IneligibleItemCount\" + \"SkippedItemCount\" "
                    + "AND \"QueuedItemCount\" >= 0 "
                    + "AND \"SucceededItemCount\" >= 0 AND \"SkippedItemCount\" >= 0 "
                    + "AND \"FailedItemCount\" >= 0 AND \"CancelledItemCount\" >= 0");
                table.HasCheckConstraint(
                    "CK_workflow_instance_version_change_batches_definitions",
                    "\"SourceWorkflowDefinitionId\" > 0 "
                    + "AND \"TargetWorkflowDefinitionId\" > 0 "
                    + "AND \"SourceWorkflowDefinitionId\" <> \"TargetWorkflowDefinitionId\"");
                table.HasCheckConstraint(
                    "CK_workflow_instance_version_change_batches_reason",
                    "char_length(btrim(\"Reason\")) BETWEEN 1 AND 1000");
                table.HasCheckConstraint(
                    "CK_workflow_instance_version_change_batches_selection",
                    "jsonb_typeof(\"SelectionJson\") = 'object'");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.WorkflowKey)
                .HasMaxLength(InstanceVersionChangeBatchConstraints.MaxWorkflowKeyLength)
                .IsRequired();
            entity.Property(e => e.Reason)
                .HasMaxLength(InstanceVersionChangeBatchConstraints.MaxReasonLength)
                .IsRequired();
            entity.Property(e => e.SelectionJson)
                .HasColumnType("jsonb")
                .IsRequired();
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.PreparedBy)
                .HasMaxLength(InstanceVersionChangeBatchConstraints.MaxActorNameLength)
                .IsRequired();
            entity.Property(e => e.PreparedByRolesJson)
                .HasColumnType("jsonb")
                .IsRequired()
                .HasDefaultValueSql("'[]'::jsonb");
            entity.Property(e => e.ConfirmedBy)
                .HasMaxLength(InstanceVersionChangeBatchConstraints.MaxActorNameLength);
            entity.Property(e => e.ConfirmedByRolesJson).HasColumnType("jsonb");
            entity.Property(e => e.IssuesJson).HasColumnType("jsonb");
            entity.Property(e => e.IdempotencyKey)
                .HasMaxLength(InstanceVersionChangeBatchConstraints.MaxIdempotencyKeyLength)
                .UseCollation("C");
            entity.Property(e => e.CancelledBy)
                .HasMaxLength(InstanceVersionChangeBatchConstraints.MaxActorNameLength);
            entity.Property(e => e.CancellationReason)
                .HasMaxLength(InstanceVersionChangeBatchConstraints.MaxReasonLength);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.Status, e.UpdatedAt, e.Id });
            entity.HasIndex(e => new { e.WorkflowKey, e.Status, e.UpdatedAt, e.Id });
            entity.HasIndex(e => new
            {
                e.SourceWorkflowDefinitionId,
                e.TargetWorkflowDefinitionId,
                e.UpdatedAt,
                e.Id
            });
            entity.HasIndex(e => new { e.PreparedBy, e.IdempotencyKey })
                .IsUnique()
                .HasFilter("\"IdempotencyKey\" IS NOT NULL");
            entity.HasIndex(e => e.PreparationJobId)
                .IsUnique()
                .HasFilter("\"PreparationJobId\" IS NOT NULL");
            entity.HasIndex(e => e.ExecutionJobId)
                .IsUnique()
                .HasFilter("\"ExecutionJobId\" IS NOT NULL");
            entity.HasOne(e => e.PreparationJob)
                .WithMany()
                .HasForeignKey(e => e.PreparationJobId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(e => e.ExecutionJob)
                .WithMany()
                .HasForeignKey(e => e.ExecutionJobId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(e => e.SourceWorkflowDefinition)
                .WithMany(e => e.SourceVersionChangeBatches)
                .HasForeignKey(e => e.SourceWorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.TargetWorkflowDefinition)
                .WithMany(e => e.TargetVersionChangeBatches)
                .HasForeignKey(e => e.TargetWorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WorkflowInstanceVersionChangeBatchItemEntity>(entity =>
        {
            entity.ToTable("workflow_instance_version_change_batch_items", table =>
            {
                table.HasCheckConstraint(
                    "CK_workflow_instance_version_change_batch_items_status",
                    "\"Status\" IN ('preparing', 'eligible', 'ineligible', 'queued', "
                    + "'succeeded', 'skipped', 'failed', 'cancelled')");
                table.HasCheckConstraint(
                    "CK_workflow_instance_version_change_batch_items_identity",
                    "\"BatchId\" > 0 AND \"InstanceId\" > 0 "
                    + "AND \"CapturedSourceWorkflowDefinitionId\" > 0");
                table.HasCheckConstraint(
                    "CK_workflow_instance_version_change_batch_items_issues",
                    "(\"BlockersJson\" IS NULL OR jsonb_typeof(\"BlockersJson\") = 'array') "
                    + "AND (\"WarningsJson\" IS NULL OR jsonb_typeof(\"WarningsJson\") = 'array')");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.BlockersJson).HasColumnType("jsonb");
            entity.Property(e => e.WarningsJson).HasColumnType("jsonb");
            entity.Property(e => e.ResultJson).HasColumnType("jsonb");
            entity.Property(e => e.ErrorCode)
                .HasMaxLength(InstanceVersionChangeBatchConstraints.MaxErrorCodeLength);
            entity.Property(e => e.ErrorDescription)
                .HasMaxLength(InstanceVersionChangeBatchConstraints.MaxErrorDescriptionLength);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.BatchId, e.InstanceId }).IsUnique();
            entity.HasIndex(e => new { e.BatchId, e.Status, e.Id });
            entity.HasIndex(e => new { e.InstanceId, e.Id });
            entity.HasIndex(e => e.CapturedSourceWorkflowDefinitionId);
            entity.HasOne(e => e.Batch)
                .WithMany(e => e.Items)
                .HasForeignKey(e => e.BatchId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.VersionChangeBatchItems)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.CapturedSourceWorkflowDefinition)
                .WithMany(e => e.VersionChangeBatchItems)
                .HasForeignKey(e => e.CapturedSourceWorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AdministrativeActionBatchEntity>(entity =>
        {
            entity.ToTable("administrative_action_batches", table =>
            {
                table.HasCheckConstraint(
                    "CK_administrative_action_batches_status",
                    "\"Status\" IN ('preparing', 'ready', 'queued', 'running', "
                    + "'completed', 'completedWithIssues', 'cancelled', 'failed')");
                table.HasCheckConstraint(
                    "CK_administrative_action_batches_counts",
                    "\"TotalItemCount\" >= 0 AND \"TotalItemCount\" <= 10000 "
                    + "AND \"EligibleItemCount\" >= 0 AND \"IneligibleItemCount\" >= 0 "
                    + "AND \"QueuedItemCount\" >= 0 AND \"SucceededItemCount\" >= 0 "
                    + "AND \"SkippedItemCount\" >= 0 AND \"FailedItemCount\" >= 0 "
                    + "AND \"CancelledItemCount\" >= 0 "
                    + "AND \"TotalAffectedTaskCount\" >= 0");
                table.HasCheckConstraint(
                    "CK_administrative_action_batches_action",
                    "\"WorkflowDefinitionId\" > 0 AND \"SourceNodeId\" > 0 "
                    + "AND \"FlowId\" > 0 "
                    + "AND ((\"ActionKind\" = 'directFlow' AND \"BoundaryNodeId\" IS NULL) "
                    + "OR (\"ActionKind\" = 'timerBoundary' AND \"BoundaryNodeId\" > 0 "
                    + "AND \"MultiInstanceMode\" IS NULL)) "
                    + "AND (\"MultiInstanceMode\" IS NULL OR \"MultiInstanceMode\" IN "
                    + "('forceParent', 'completeAllChildren'))");
                table.HasCheckConstraint(
                    "CK_administrative_action_batches_action_snapshot",
                    "jsonb_typeof(\"ActionSnapshotJson\") = 'object'");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.WorkflowKey)
                .HasMaxLength(AdministrativeActionConstraints.MaxWorkflowKeyLength)
                .IsRequired();
            entity.Property(e => e.ActionKind)
                .HasMaxLength(32)
                .IsRequired();
            entity.Property(e => e.MultiInstanceMode)
                .HasMaxLength(32);
            entity.Property(e => e.ActionSnapshotJson)
                .HasColumnType("jsonb")
                .IsRequired()
                .HasDefaultValueSql("'{}'::jsonb");
            entity.Property(e => e.Reason)
                .HasMaxLength(AdministrativeActionConstraints.MaxReasonLength);
            entity.Property(e => e.CommonVariablesJson)
                .HasColumnType("jsonb")
                .IsRequired()
                .HasDefaultValueSql("'{}'::jsonb");
            entity.Property(e => e.SelectionJson).HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.PreparedBy)
                .HasMaxLength(AdministrativeActionConstraints.MaxActorNameLength)
                .IsRequired();
            entity.Property(e => e.PreparedByRolesJson)
                .HasColumnType("jsonb")
                .IsRequired()
                .HasDefaultValueSql("'[]'::jsonb");
            entity.Property(e => e.ConfirmedBy)
                .HasMaxLength(AdministrativeActionConstraints.MaxActorNameLength);
            entity.Property(e => e.ConfirmedByRolesJson).HasColumnType("jsonb");
            entity.Property(e => e.IssuesJson).HasColumnType("jsonb");
            entity.Property(e => e.IdempotencyKey)
                .HasMaxLength(AdministrativeActionConstraints.MaxIdempotencyKeyLength)
                .UseCollation("C");
            entity.Property(e => e.CancelledBy)
                .HasMaxLength(AdministrativeActionConstraints.MaxActorNameLength);
            entity.Property(e => e.CancellationReason)
                .HasMaxLength(AdministrativeActionConstraints.MaxReasonLength);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.Status, e.UpdatedAt, e.Id });
            entity.HasIndex(e => new { e.WorkflowKey, e.Status, e.UpdatedAt, e.Id });
            entity.HasIndex(e => new
            {
                e.WorkflowDefinitionId,
                e.SourceNodeId,
                e.ActionKind,
                e.FlowId,
                e.UpdatedAt,
                e.Id
            });
            entity.HasIndex(e => new { e.PreparedBy, e.IdempotencyKey })
                .IsUnique()
                .HasFilter("\"IdempotencyKey\" IS NOT NULL");
            entity.HasIndex(e => e.PreparationJobId)
                .IsUnique()
                .HasFilter("\"PreparationJobId\" IS NOT NULL");
            entity.HasIndex(e => e.ExecutionJobId)
                .IsUnique()
                .HasFilter("\"ExecutionJobId\" IS NOT NULL");
            entity.HasOne(e => e.PreparationJob)
                .WithMany()
                .HasForeignKey(e => e.PreparationJobId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(e => e.ExecutionJob)
                .WithMany()
                .HasForeignKey(e => e.ExecutionJobId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(e => e.WorkflowDefinition)
                .WithMany()
                .HasForeignKey(e => e.WorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AdministrativeActionBatchItemEntity>(entity =>
        {
            entity.ToTable("administrative_action_batch_items", table =>
            {
                table.HasCheckConstraint(
                    "CK_administrative_action_batch_items_status",
                    "\"Status\" IN ('preparing', 'eligible', 'ineligible', 'queued', "
                    + "'succeeded', 'skipped', 'failed', 'cancelled')");
                table.HasCheckConstraint(
                    "CK_administrative_action_batch_items_position",
                    "((\"PositionKind\" = 'userTask' AND \"UserTaskId\" IS NOT NULL "
                    + "AND \"MultiInstanceExecutionId\" IS NULL) OR "
                    + "(\"PositionKind\" = 'multiInstanceExecution' "
                    + "AND \"UserTaskId\" IS NULL "
                    + "AND \"MultiInstanceExecutionId\" IS NOT NULL)) "
                    + "AND \"SourceNodeId\" > 0 AND \"FlowId\" > 0 "
                    + "AND \"AffectedTaskCount\" >= 0 "
                    + "AND \"AffectedTaskCount\" <= 10000");
                table.HasCheckConstraint(
                    "CK_administrative_action_batch_items_timer_fence",
                    "((\"TimerSubscriptionId\" IS NULL AND \"TimerJobId\" IS NULL "
                    + "AND \"CapturedTimerOccurrence\" IS NULL "
                    + "AND \"CapturedTimerStatus\" IS NULL "
                    + "AND \"CapturedTimerSubscriptionUpdatedAt\" IS NULL) OR "
                    + "(\"TimerSubscriptionId\" IS NOT NULL "
                    + "AND \"CapturedTimerOccurrence\" IS NOT NULL "
                    + "AND \"CapturedTimerStatus\" IN "
                    + "('active', 'paused', 'completed', 'cancelled') "
                    + "AND \"CapturedTimerSubscriptionUpdatedAt\" IS NOT NULL))");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.PositionKind).HasMaxLength(32).IsRequired();
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.CapturedTimerStatus).HasMaxLength(32);
            entity.Property(e => e.IssuesJson).HasColumnType("jsonb");
            entity.Property(e => e.ResultJson).HasColumnType("jsonb");
            entity.Property(e => e.ErrorCode)
                .HasMaxLength(AdministrativeActionConstraints.MaxErrorCodeLength);
            entity.Property(e => e.ErrorDescription)
                .HasMaxLength(AdministrativeActionConstraints.MaxErrorDescriptionLength);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.BatchId, e.UserTaskId })
                .IsUnique()
                .HasFilter("\"UserTaskId\" IS NOT NULL");
            entity.HasIndex(e => new { e.BatchId, e.MultiInstanceExecutionId })
                .IsUnique()
                .HasFilter("\"MultiInstanceExecutionId\" IS NOT NULL");
            entity.HasIndex(e => new { e.BatchId, e.Status, e.Id });
            entity.HasIndex(e => new { e.InstanceId, e.Id });
            entity.HasIndex(e => new { e.WorkflowDefinitionId, e.FlowId });
            entity.HasOne(e => e.Batch)
                .WithMany(e => e.Items)
                .HasForeignKey(e => e.BatchId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.AdministrativeActionBatchItems)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.UserTask)
                .WithMany()
                .HasForeignKey(e => e.UserTaskId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.MultiInstanceExecution)
                .WithMany()
                .HasForeignKey(e => e.MultiInstanceExecutionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Token)
                .WithMany()
                .HasForeignKey(e => e.TokenId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.WorkflowDefinition)
                .WithMany(e => e.AdministrativeActionBatchItems)
                .HasForeignKey(e => e.WorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.TimerSubscription)
                .WithMany()
                .HasForeignKey(e => e.TimerSubscriptionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<InstanceVariableUpdateAuditEntity>(entity =>
        {
            entity.ToTable("instance_variable_updates", table =>
            {
                table.HasCheckConstraint(
                    "CK_instance_variable_updates_batch_correlation",
                    "(\"BatchId\" IS NULL AND \"BatchItemId\" IS NULL) OR "
                    + "(\"BatchId\" IS NOT NULL AND \"BatchItemId\" IS NOT NULL)");
                table.HasCheckConstraint(
                    "CK_instance_variable_updates_requested_variables",
                    "jsonb_typeof(\"RequestedVariablesJson\") = 'array'");
            });
            entity.HasKey(e => e.Id);
            entity.HasAlternateKey(e => new { e.Id, e.InstanceId });
            entity.Property(e => e.PerformedBy)
                .HasMaxLength(InstanceVariableUpdateConstraints.MaxActorNameLength)
                .IsRequired();
            entity.Property(e => e.PerformedByRolesJson)
                .HasColumnType("jsonb")
                .IsRequired()
                .HasDefaultValueSql("'[]'::jsonb");
            entity.Property(e => e.Reason)
                .HasMaxLength(InstanceVariableUpdateConstraints.MaxReasonLength);
            entity.Property(e => e.RequestedVariablesJson)
                .HasColumnType("jsonb")
                .IsRequired();
            entity.Property(e => e.ResultJson)
                .HasColumnType("jsonb")
                .IsRequired()
                .HasDefaultValueSql("'{}'::jsonb");
            entity.Property(e => e.IdempotencyKey)
                .HasMaxLength(InstanceVariableUpdateConstraints.MaxIdempotencyKeyLength)
                .UseCollation("C");
            entity.Property(e => e.PerformedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.InstanceId, e.PerformedAt, e.Id });
            entity.HasIndex(e => new { e.InstanceId, e.Id });
            entity.HasIndex(e => e.WorkflowDefinitionId);
            entity.HasIndex(e => new { e.InstanceId, e.PerformedBy, e.IdempotencyKey })
                .IsUnique()
                .HasFilter("\"IdempotencyKey\" IS NOT NULL");
            entity.HasIndex(e => e.BatchId)
                .HasFilter("\"BatchId\" IS NOT NULL");
            entity.HasIndex(e => new { e.BatchItemId, e.BatchId, e.InstanceId })
                .IsUnique()
                .HasFilter("\"BatchItemId\" IS NOT NULL");
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.VariableUpdates)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.WorkflowDefinition)
                .WithMany()
                .HasForeignKey(e => e.WorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Batch)
                .WithMany(e => e.Updates)
                .HasForeignKey(e => e.BatchId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.BatchItem)
                .WithOne()
                // BatchItemId is the sole stored operation pointer. Repositories
                // derive an item's operation id from this audit row, avoiding two
                // independently mutable one-to-one columns.
                .HasForeignKey<InstanceVariableUpdateAuditEntity>(e => new
                {
                    e.BatchItemId,
                    e.BatchId,
                    e.InstanceId
                })
                .HasPrincipalKey<InstanceVariableUpdateBatchItemEntity>(e => new
                {
                    e.Id,
                    e.BatchId,
                    e.InstanceId
                })
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<InstanceVariableUpdateBatchEntity>(entity =>
        {
            entity.ToTable("instance_variable_update_batches", table =>
            {
                table.HasCheckConstraint(
                    "CK_instance_variable_update_batches_status",
                    "\"Status\" IN ('preparing', 'ready', 'queued', 'running', "
                    + "'completed', 'completedWithIssues', 'cancelled', 'failed')");
                table.HasCheckConstraint(
                    "CK_instance_variable_update_batches_counts",
                    "\"TotalItemCount\" >= 0 AND \"TotalItemCount\" <= 10000 "
                    + "AND \"EligibleItemCount\" >= 0 AND \"IneligibleItemCount\" >= 0 "
                    + "AND \"WarningItemCount\" >= 0 AND \"QueuedItemCount\" >= 0 "
                    + "AND \"SucceededItemCount\" >= 0 AND \"SkippedItemCount\" >= 0 "
                    + "AND \"FailedItemCount\" >= 0 AND \"CancelledItemCount\" >= 0");
                table.HasCheckConstraint(
                    "CK_instance_variable_update_batches_variables",
                    "jsonb_typeof(\"VariablesJson\") = 'array' "
                    + "AND jsonb_array_length(\"VariablesJson\") BETWEEN 1 AND 100");
                table.HasCheckConstraint(
                    "CK_instance_variable_update_batches_selection",
                    "jsonb_typeof(\"SelectionJson\") = 'object'");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.WorkflowKey)
                .HasMaxLength(InstanceVariableUpdateConstraints.MaxWorkflowKeyLength)
                .IsRequired();
            entity.Property(e => e.VariablesJson).HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.SelectionJson).HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.Reason)
                .HasMaxLength(InstanceVariableUpdateConstraints.MaxReasonLength);
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.PreparedBy)
                .HasMaxLength(InstanceVariableUpdateConstraints.MaxActorNameLength)
                .IsRequired();
            entity.Property(e => e.PreparedByRolesJson)
                .HasColumnType("jsonb")
                .IsRequired()
                .HasDefaultValueSql("'[]'::jsonb");
            entity.Property(e => e.ConfirmedBy)
                .HasMaxLength(InstanceVariableUpdateConstraints.MaxActorNameLength);
            entity.Property(e => e.ConfirmedByRolesJson).HasColumnType("jsonb");
            entity.Property(e => e.IssuesJson).HasColumnType("jsonb");
            entity.Property(e => e.IdempotencyKey)
                .HasMaxLength(InstanceVariableUpdateConstraints.MaxIdempotencyKeyLength)
                .UseCollation("C");
            entity.Property(e => e.CancelledBy)
                .HasMaxLength(InstanceVariableUpdateConstraints.MaxActorNameLength);
            entity.Property(e => e.CancellationReason)
                .HasMaxLength(InstanceVariableUpdateConstraints.MaxReasonLength);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.Status, e.UpdatedAt, e.Id });
            entity.HasIndex(e => new { e.WorkflowKey, e.Status, e.UpdatedAt, e.Id });
            entity.HasIndex(e => new { e.PreparedBy, e.IdempotencyKey })
                .IsUnique()
                .HasFilter("\"IdempotencyKey\" IS NOT NULL");
        });

        modelBuilder.Entity<InstanceVariableUpdateBatchItemEntity>(entity =>
        {
            entity.ToTable("instance_variable_update_batch_items", table =>
            {
                table.HasCheckConstraint(
                    "CK_instance_variable_update_batch_items_status",
                    "\"Status\" IN ('preparing', 'eligible', 'ineligible', 'queued', "
                    + "'succeeded', 'skipped', 'failed', 'cancelled')");
                table.HasCheckConstraint(
                    "CK_instance_variable_update_batch_items_identity",
                    "\"BatchId\" > 0 AND \"InstanceId\" > 0 "
                    + "AND \"CapturedWorkflowDefinitionId\" > 0");
                table.HasCheckConstraint(
                    "CK_instance_variable_update_batch_items_json",
                    "(\"PlanJson\" IS NULL OR jsonb_typeof(\"PlanJson\") = 'array') "
                    + "AND (\"WarningsJson\" IS NULL OR jsonb_typeof(\"WarningsJson\") = 'array')");
            });
            entity.HasKey(e => e.Id);
            entity.HasAlternateKey(e => new { e.Id, e.BatchId, e.InstanceId });
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.PlanJson).HasColumnType("jsonb");
            entity.Property(e => e.WarningsJson).HasColumnType("jsonb");
            entity.Property(e => e.ResultJson).HasColumnType("jsonb");
            entity.Property(e => e.ErrorCode)
                .HasMaxLength(InstanceVariableUpdateConstraints.MaxErrorCodeLength);
            entity.Property(e => e.ErrorDescription)
                .HasMaxLength(InstanceVariableUpdateConstraints.MaxErrorDescriptionLength);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.BatchId, e.InstanceId }).IsUnique();
            entity.HasIndex(e => new { e.BatchId, e.Status, e.Id });
            entity.HasIndex(e => new { e.BatchId, e.CapturedWorkflowDefinitionId, e.Status, e.Id });
            entity.HasIndex(e => new { e.InstanceId, e.Id });
            entity.HasOne(e => e.Batch)
                .WithMany(e => e.Items)
                .HasForeignKey(e => e.BatchId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.VariableUpdateBatchItems)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.CapturedWorkflowDefinition)
                .WithMany()
                .HasForeignKey(e => e.CapturedWorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<InstanceVariableUpdateBatchJobLinkEntity>(entity =>
        {
            entity.ToTable("instance_variable_update_batch_jobs", table =>
            {
                table.HasTrigger("TR_instance_variable_update_batch_jobs_validate_live_job");
                table.HasCheckConstraint(
                    "CK_instance_variable_update_batch_jobs_phase",
                    "\"Phase\" IN ('prepare', 'execute')");
                table.HasCheckConstraint(
                    "CK_instance_variable_update_batch_jobs_identity",
                    "\"BatchId\" > 0 AND \"WorkflowDefinitionId\" > 0 "
                    + "AND \"OriginalJobId\" > 0");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Phase).HasMaxLength(16).IsRequired();
            entity.HasIndex(e => new { e.BatchId, e.WorkflowDefinitionId, e.Phase }).IsUnique();
            entity.HasIndex(e => e.OriginalJobId).IsUnique();
            entity.HasIndex(e => e.JobId)
                .IsUnique()
                .HasFilter("\"JobId\" IS NOT NULL");
            entity.HasOne(e => e.Batch)
                .WithMany(e => e.JobLinks)
                .HasForeignKey(e => e.BatchId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.WorkflowDefinition)
                .WithMany()
                .HasForeignKey(e => e.WorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Job)
                .WithMany()
                .HasForeignKey(e => e.JobId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<WorkflowSettingEntity>(entity =>
        {
            entity.ToTable("workflow_settings");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Namespace).HasMaxLength(300);
            entity.Property(e => e.Name).HasMaxLength(300).IsRequired();
            entity.Property(e => e.Value).HasColumnType("jsonb");
            entity.Property(e => e.Description).HasMaxLength(1000);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.Namespace, e.Name }).IsUnique();
        });

        modelBuilder.Entity<EngineSettingEntity>(entity =>
        {
            entity.ToTable("engine_settings");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Namespace).HasMaxLength(300);
            entity.Property(e => e.Key).HasMaxLength(300).IsRequired();
            entity.Property(e => e.Value).IsRequired();
            entity.Property(e => e.Description).HasMaxLength(1000);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.CreatedBy).HasMaxLength(300);
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedBy).HasMaxLength(300);
            entity.HasIndex(e => new { e.Namespace, e.Key }).IsUnique();
        });

        modelBuilder.Entity<BusinessCalendarEntity>(entity =>
        {
            entity.ToTable("business_calendars");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).HasColumnType("citext").HasMaxLength(100).IsRequired();
            entity.Property(e => e.Description).HasMaxLength(1000);
            entity.Property(e => e.TimeZone).HasMaxLength(100).IsRequired();
            entity.Property(e => e.WeeklyHours).HasColumnType("jsonb");
            entity.Property(e => e.Holidays).HasColumnType("jsonb");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => e.Name).IsUnique();
        });

        modelBuilder.Entity<CallActivityExecutionEntity>(entity =>
        {
            entity.ToTable("call_activity_executions", table =>
            {
                table.HasCheckConstraint(
                    "CK_call_activity_executions_state",
                    "\"State\" IN ('queued', 'running', 'completed', 'failed', 'cancelled')");
                // One past the deepest instance: a call blocked there records the depth it
                // asked for, and no child can ever be created at it.
                table.HasCheckConstraint(
                    "CK_call_activity_executions_depth",
                    $"\"ChildDepth\" BETWEEN 1 AND {CallActivityConstraints.MaxSupportedDepth + 1}");
                // Running holds a reservation, a settled call holds none, and only a
                // queued call with no child may be unreserved.
                table.HasCheckConstraint(
                    "CK_call_activity_executions_reservation",
                    "(\"State\" = 'queued' AND \"ChildInstanceId\" IS NULL) OR "
                    + "(\"State\" = 'running' AND \"CapacityReserved\") OR "
                    + "(\"State\" IN ('completed', 'failed', 'cancelled') AND NOT \"CapacityReserved\")");
                table.HasCheckConstraint(
                    "CK_call_activity_executions_child_shape",
                    "(\"State\" = 'running' AND \"ChildInstanceId\" IS NOT NULL) OR \"State\" <> 'running'");
                table.HasCheckConstraint(
                    "CK_call_activity_executions_child_resolution",
                    "(\"ChildInstanceId\" IS NULL AND \"ChildDefinitionId\" IS NULL AND \"ChildStartEventId\" IS NULL) OR "
                    + "(\"ChildInstanceId\" IS NOT NULL AND \"ChildDefinitionId\" IS NOT NULL AND \"ChildStartEventId\" IS NOT NULL)");
                table.HasCheckConstraint(
                    "CK_call_activity_executions_settlement",
                    "(\"State\" IN ('queued', 'running') AND \"SettledAt\" IS NULL) OR "
                    + "(\"State\" IN ('completed', 'failed', 'cancelled') AND \"SettledAt\" IS NOT NULL)");
                table.HasCheckConstraint(
                    "CK_call_activity_executions_admission",
                    "NOT \"CapacityReserved\" OR \"AdmittedAt\" IS NOT NULL");
                // The composite item FK is MATCH SIMPLE; this keeps a half-set pair from
                // bypassing it or from leaving an ordinary call naming a body.
                table.HasCheckConstraint(
                    "CK_call_activity_executions_automatic_item_pair",
                    "(\"AutomaticMultiInstanceItemId\" IS NULL) = (\"MultiInstanceExecutionId\" IS NULL)");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.TargetWorkflowKey).HasMaxLength(CallActivityConstraints.MaxWorkflowKeyLength).IsRequired();
            entity.Property(e => e.State).HasMaxLength(32).IsRequired();
            entity.Property(e => e.CapacityReserved).HasDefaultValue(false);
            entity.Property(e => e.ContractJson).HasColumnType("jsonb");
            entity.Property(e => e.InputValuesJson).HasColumnType("jsonb");
            entity.Property(e => e.FailureCode).HasMaxLength(100);
            entity.Property(e => e.FailureDescription).HasMaxLength(CallActivityConstraints.MaxFailureDescriptionLength);
            entity.Property(e => e.ChildFaultCode).HasMaxLength(ErrorEndConstraints.MaxCodeLength);
            entity.Property(e => e.CausedBy).HasMaxLength(UserTaskConstraints.MaxActorNameLength);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.ParentInstanceId, e.ParentTokenId, e.ActivationId }).IsUnique()
                .HasFilter("\"AutomaticMultiInstanceItemId\" IS NULL");
            entity.HasIndex(e => e.AutomaticMultiInstanceItemId).IsUnique()
                .HasFilter("\"AutomaticMultiInstanceItemId\" IS NOT NULL");
            entity.HasOne(e => e.AutomaticMultiInstanceItem).WithMany()
                .HasForeignKey(e => new { e.AutomaticMultiInstanceItemId, e.MultiInstanceExecutionId, e.ParentInstanceId })
                .HasPrincipalKey(e => new { e.Id, e.MultiInstanceExecutionId, e.InstanceId }).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(e => e.ChildInstanceId)
                .IsUnique()
                .HasFilter("\"ChildInstanceId\" IS NOT NULL");
            entity.HasIndex(e => new { e.ParentInstanceId, e.Id }).IsDescending(false, true);
            entity.HasIndex(e => new { e.ParentTokenId, e.State })
                .HasFilter("\"State\" IN ('queued', 'running')");
            entity.HasIndex(e => e.RootInstanceId)
                .HasDatabaseName("IX_call_activity_executions_root_reserved")
                .HasFilter("\"CapacityReserved\" AND \"State\" IN ('queued', 'running')");
            entity.HasIndex(e => e.ParentDefinitionId);
            entity.HasIndex(e => e.ChildDefinitionId);
            entity.HasIndex(e => e.ParentNodeExecutionId);
            entity.HasOne(e => e.ParentInstance)
                .WithMany()
                .HasForeignKey(e => e.ParentInstanceId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.ParentToken)
                .WithMany()
                .HasForeignKey(e => e.ParentTokenId)
                .OnDelete(DeleteBehavior.Restrict);
            // The visit's audit row can be pruned; the activation id remains the ownership fence.
            entity.HasOne(e => e.ParentNodeExecution)
                .WithMany()
                .HasForeignKey(e => e.ParentNodeExecutionId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(e => e.ParentDefinition)
                .WithMany()
                .HasForeignKey(e => e.ParentDefinitionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.ChildDefinition)
                .WithMany()
                .HasForeignKey(e => e.ChildDefinitionId)
                .OnDelete(DeleteBehavior.Restrict);
            // Set only by the transaction that creates the child, so its check waits on nothing.
            entity.HasOne(e => e.ChildInstance)
                .WithMany()
                .HasForeignKey(e => e.ChildInstanceId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CallActivityResultEntity>(entity =>
        {
            entity.ToTable("call_activity_results", table =>
                table.HasCheckConstraint(
                    "CK_call_activity_results_outcome",
                    "\"Outcome\" IN ('completed', 'faulted', 'cancelled')"));
            entity.HasKey(e => e.ChildInstanceId);
            entity.Property(e => e.ChildInstanceId).ValueGeneratedNever();
            entity.Property(e => e.Outcome).HasMaxLength(32).IsRequired();
            entity.Property(e => e.OutputValuesJson).HasColumnType("jsonb");
            entity.Property(e => e.FailureCode).HasMaxLength(100);
            entity.Property(e => e.FailureDescription).HasMaxLength(CallActivityConstraints.MaxFailureDescriptionLength);
            entity.Property(e => e.ChildFaultCode).HasMaxLength(ErrorEndConstraints.MaxCodeLength);
            entity.HasIndex(e => e.InvocationId).IsUnique();
            entity.HasOne(e => e.ChildInstance)
                .WithMany()
                .HasForeignKey(e => e.ChildInstanceId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Invocation)
                .WithMany()
                .HasForeignKey(e => e.InvocationId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WorkflowDefinitionCallTargetEntity>(entity =>
        {
            entity.ToTable("workflow_definition_call_targets");
            entity.HasKey(e => new { e.WorkflowDefinitionId, e.NodeId });
            entity.Property(e => e.TargetWorkflowKey).HasMaxLength(CallActivityConstraints.MaxWorkflowKeyLength).IsRequired();
            entity.HasIndex(e => e.TargetWorkflowKey);
            entity.HasOne(e => e.WorkflowDefinition)
                .WithMany(e => e.CallTargets)
                .HasForeignKey(e => e.WorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkflowDefinitionBusinessCalendarEntity>(entity =>
        {
            entity.ToTable("workflow_definition_business_calendars");
            entity.HasKey(e => new { e.WorkflowDefinitionId, e.BusinessCalendarId });
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => e.BusinessCalendarId);
            entity.HasOne(e => e.WorkflowDefinition)
                .WithMany(e => e.BusinessCalendarReferences)
                .HasForeignKey(e => e.WorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Cascade);
            // Deleting a calendar is refused while it is in use; the references of unpublished versions
            // without running work go with it, and publishing such a version checks its calendars again.
            entity.HasOne(e => e.BusinessCalendar)
                .WithMany(e => e.DefinitionReferences)
                .HasForeignKey(e => e.BusinessCalendarId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserDelegationEntity>(entity =>
        {
            entity.ToTable("user_delegations", table =>
            {
                table.HasCheckConstraint(
                    "CK_user_delegations_validity",
                    "\"ValidUntil\" > \"ValidFrom\"");
                table.HasCheckConstraint(
                    "CK_user_delegations_acceptance_state",
                    "\"AcceptanceState\" IN ('notRequired', 'pending', 'accepted', 'rejected')");
                table.HasCheckConstraint(
                    "CK_user_delegations_acceptance_shape",
                    "((NOT \"RequiresAcceptance\" AND \"AcceptanceState\" = 'notRequired' "
                    + "AND \"DecisionBy\" IS NULL AND \"DecisionAt\" IS NULL AND \"DecisionReason\" IS NULL) "
                    + "OR (\"RequiresAcceptance\" AND \"AcceptanceState\" = 'pending' "
                    + "AND \"DecisionBy\" IS NULL AND \"DecisionAt\" IS NULL AND \"DecisionReason\" IS NULL) "
                    + "OR (\"RequiresAcceptance\" AND \"AcceptanceState\" IN ('accepted', 'rejected') "
                    + "AND \"DecisionBy\" IS NOT NULL AND \"DecisionAt\" IS NOT NULL))");
                table.HasCheckConstraint(
                    "CK_user_delegations_revocation_shape",
                    "((\"RevokedAt\" IS NULL AND \"RevokedBy\" IS NULL AND \"RevocationReason\" IS NULL) "
                    + "OR (\"RevokedAt\" IS NOT NULL AND \"RevokedBy\" IS NOT NULL))");
                table.HasCheckConstraint(
                    "CK_user_delegations_timestamps",
                    "\"UpdatedAt\" >= \"CreatedAt\" "
                    + "AND (\"DecisionAt\" IS NULL OR \"DecisionAt\" >= \"CreatedAt\") "
                    + "AND (\"RevokedAt\" IS NULL OR \"RevokedAt\" >= \"CreatedAt\")");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Delegator)
                .HasColumnType("citext")
                .HasMaxLength(UserDelegationConstraints.MaxActorNameLength)
                .IsRequired();
            entity.Property(e => e.Delegate)
                .HasColumnType("citext")
                .HasMaxLength(UserDelegationConstraints.MaxActorNameLength)
                .IsRequired();
            entity.Property(e => e.WorkflowKey)
                .HasMaxLength(UserDelegationConstraints.MaxWorkflowKeyLength)
                .IsRequired();
            entity.Property(e => e.AcceptanceState).HasMaxLength(32).IsRequired();
            entity.Property(e => e.CreatedBy)
                .HasMaxLength(UserDelegationConstraints.MaxActorNameLength)
                .IsRequired();
            entity.Property(e => e.CreationReason)
                .HasMaxLength(UserDelegationConstraints.MaxReasonLength);
            entity.Property(e => e.DecisionBy)
                .HasMaxLength(UserDelegationConstraints.MaxActorNameLength);
            entity.Property(e => e.DecisionReason)
                .HasMaxLength(UserDelegationConstraints.MaxReasonLength);
            entity.Property(e => e.RevokedBy)
                .HasMaxLength(UserDelegationConstraints.MaxActorNameLength);
            entity.Property(e => e.RevocationReason)
                .HasMaxLength(UserDelegationConstraints.MaxReasonLength);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new
            {
                e.Delegate,
                e.WorkflowKey,
                e.AcceptanceState,
                e.RevokedAt,
                e.ValidFrom,
                e.ValidUntil
            });
            entity.HasIndex(e => new
            {
                e.Delegator,
                e.WorkflowKey,
                e.CreatedAt,
                e.Id
            });
            entity.HasIndex(e => new
            {
                e.Delegator,
                e.Delegate,
                e.WorkflowKey,
                e.AcceptanceState,
                e.RevokedAt,
                e.ValidFrom,
                e.ValidUntil
            });
            entity.HasIndex(e => new { e.WorkflowKey, e.ValidUntil });
        });

        modelBuilder.Entity<WorkflowDelegationPolicyEntity>(entity =>
        {
            entity.ToTable("workflow_delegation_policies");
            entity.HasKey(e => e.WorkflowKey);
            entity.Property(e => e.WorkflowKey)
                .HasMaxLength(UserDelegationConstraints.MaxWorkflowKeyLength);
            entity.Property(e => e.CreatedBy)
                .HasMaxLength(UserDelegationConstraints.MaxActorNameLength)
                .IsRequired();
            entity.Property(e => e.UpdatedBy)
                .HasMaxLength(UserDelegationConstraints.MaxActorNameLength)
                .IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
        });

        modelBuilder.Entity<WorkflowJobSnapshotEntity>(entity =>
        {
            entity.ToTable("workflow_job_snapshots", table =>
            {
                table.HasCheckConstraint(
                    "CK_workflow_job_snapshots_size",
                    "\"SizeBytes\" >= 0 AND \"SizeBytes\" <= 1048576");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Kind).HasMaxLength(64).IsRequired();
            entity.Property(e => e.InvocationJson).HasColumnType("jsonb");
            entity.Property(e => e.VariablesJson).HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.OutputVariableVersionsJson).HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.SharedVariableRevisionsJson).HasColumnType("jsonb");
            entity.Property(e => e.SharedOutputValueVersionsJson).HasColumnType("jsonb");
            entity.Property(e => e.FlowInfoJson).HasColumnType("jsonb");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => e.CreatedAt);
        });

        modelBuilder.Entity<TimerSubscriptionEntity>(entity =>
        {
            entity.ToTable("timer_subscriptions", table =>
            {
                table.HasCheckConstraint(
                    "CK_timer_subscriptions_status",
                    "\"Status\" IN ('active', 'paused', 'completed', 'cancelled')");
                table.HasCheckConstraint(
                    "CK_timer_subscriptions_schedule_kind",
                    "\"ScheduleKind\" IN ('timeDate', 'timeDuration', 'timeCycle', 'cron')");
                // A cron schedule belongs to a timer start, runs in a named zone, and counts no business calendar;
                // every other kind has no zone. AddCronTimerSchedules adds these as NOT VALID, and
                // ValidateCronTimerScheduleConstraints validates them outside a transaction.
                table.HasCheckConstraint(
                    "CK_timer_subscriptions_cron_shape",
                    CronShapeConstraintSql);
                // A cron schedule ends only when it is cancelled, so neither a defect nor a Worker that cannot read
                // cron can end one after a single firing.
                table.HasCheckConstraint(
                    "CK_timer_subscriptions_cron_not_completed",
                    CronNotCompletedConstraintSql);
                table.HasCheckConstraint(
                    "CK_timer_subscriptions_occurrence",
                    "\"Occurrence\" >= 0");
                table.HasCheckConstraint(
                    "CK_timer_subscriptions_terminal_time",
                    "(\"Status\" IN ('active', 'paused') AND \"CompletedAt\" IS NULL) OR "
                    + "(\"Status\" IN ('completed', 'cancelled') AND \"CompletedAt\" IS NOT NULL)");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.WorkflowKey).HasMaxLength(300).IsRequired();
            entity.Property(e => e.TimerNodeName).HasMaxLength(300).IsRequired();
            entity.Property(e => e.ScheduleKind).HasMaxLength(32).IsRequired();
            entity.Property(e => e.ScheduleExpression).HasMaxLength(300).IsRequired();
            entity.Property(e => e.ScheduleCalendar).HasMaxLength(100);
            entity.Property(e => e.ScheduleTimeZone).HasMaxLength(100);
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.Status, e.NextDueAt, e.Id });
            entity.HasIndex(e => new
                {
                    e.InstanceId,
                    e.TokenId,
                    e.ActivationId,
                    e.TimerNodeId
                })
                .IsUnique()
                .HasFilter("\"InstanceId\" IS NOT NULL AND \"TokenId\" IS NOT NULL");
            entity.HasIndex(e => new { e.WorkflowDefinitionId, e.TimerNodeId })
                .IsUnique()
                .HasFilter(
                    "\"InstanceId\" IS NULL AND \"Status\" IN ('active', 'paused')");
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.TimerSubscriptions)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.WorkflowDefinition)
                .WithMany()
                .HasForeignKey(e => new { e.WorkflowDefinitionId, e.WorkflowKey })
                .HasPrincipalKey(e => new { e.Id, e.WorkflowKey })
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Token)
                .WithMany(e => e.TimerSubscriptions)
                .HasForeignKey(e => e.TokenId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ConditionalBoundarySubscriptionEntity>(entity =>
        {
            entity.ToTable("conditional_boundary_subscriptions", table =>
            {
                table.HasCheckConstraint(
                    "CK_conditional_boundary_subscriptions_status",
                    "\"Status\" IN ('active', 'completed', 'cancelled')");
                table.HasCheckConstraint(
                    "CK_conditional_boundary_subscriptions_delivery_mode",
                    "\"DeliveryMode\" IN ('atomic', 'durableAsync')");
                table.HasCheckConstraint(
                    "CK_conditional_boundary_subscriptions_occurrence",
                    "\"Occurrence\" >= 0");
                table.HasCheckConstraint(
                    "CK_conditional_boundary_subscriptions_terminal_time",
                    "(\"Status\" = 'active' AND \"CompletedAt\" IS NULL) OR "
                    + "(\"Status\" IN ('completed', 'cancelled') AND \"CompletedAt\" IS NOT NULL)");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.WorkflowKey).HasMaxLength(300).IsRequired();
            entity.Property(e => e.BoundaryNodeName).HasMaxLength(300).IsRequired();
            entity.Property(e => e.Condition).HasMaxLength(ConditionalDefinitionRules.MaxConditionLength).IsRequired();
            entity.Property(e => e.DeliveryMode).HasMaxLength(32).IsRequired();
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new
                {
                    e.InstanceId,
                    e.HostTokenId,
                    e.HostActivationId,
                    e.BoundaryNodeId
                })
                .IsUnique();
            entity.HasIndex(e => new
                {
                    e.InstanceId,
                    e.BoundaryNodeId,
                    e.HostTokenId,
                    e.Id
                })
                .HasFilter("\"Status\" = 'active'");
            entity.HasIndex(e => new
                {
                    e.InstanceId,
                    e.HostTokenId,
                    e.HostActivationId,
                    e.Status
                });
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.ConditionalBoundarySubscriptions)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.WorkflowDefinition)
                .WithMany()
                .HasForeignKey(e => new { e.WorkflowDefinitionId, e.WorkflowKey })
                .HasPrincipalKey(e => new { e.Id, e.WorkflowKey })
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.HostToken)
                .WithMany(e => e.ConditionalBoundarySubscriptions)
                .HasForeignKey(e => e.HostTokenId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SignalSubscriptionEntity>(entity =>
        {
            entity.ToTable("signal_subscriptions", table =>
            {
                table.HasCheckConstraint(
                    "CK_signal_subscriptions_status",
                    "\"Status\" IN ('active', 'completed', 'cancelled')");
                table.HasCheckConstraint(
                    "CK_signal_subscriptions_occurrence",
                    "\"Occurrence\" >= 0");
                table.HasCheckConstraint(
                    "CK_signal_subscriptions_terminal_time",
                    "(\"Status\" = 'active' AND \"CompletedAt\" IS NULL) OR "
                    + "(\"Status\" IN ('completed', 'cancelled') AND \"CompletedAt\" IS NOT NULL)");
                // A catch always consumes the signal it receives.
                table.HasCheckConstraint(
                    "CK_signal_subscriptions_catch_consumes",
                    "\"AttachedToNodeId\" IS NOT NULL OR \"CancelActivity\"");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.WorkflowKey).HasMaxLength(300).IsRequired();
            entity.Property(e => e.SignalNodeName).HasMaxLength(300).IsRequired();
            entity.Property(e => e.SignalName)
                .HasMaxLength(SignalEventRules.MaxNameLength)
                .UseCollation("C")
                .IsRequired();
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.InstanceId, e.TokenId, e.ActivationId, e.SignalNodeId })
                .IsUnique();
            entity.HasIndex(e => new { e.SignalName, e.WorkflowKey, e.Id })
                .HasDatabaseName("IX_signal_subscriptions_active_name")
                .HasFilter("\"Status\" = 'active'");
            entity.HasIndex(e => new { e.InstanceId, e.TokenId })
                .HasDatabaseName("IX_signal_subscriptions_active_token")
                .HasFilter("\"Status\" = 'active'");
            entity.HasIndex(e => e.TokenId);
            entity.HasOne(e => e.Instance)
                .WithMany()
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.WorkflowDefinition)
                .WithMany()
                .HasForeignKey(e => new { e.WorkflowDefinitionId, e.WorkflowKey })
                .HasPrincipalKey(e => new { e.Id, e.WorkflowKey })
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Token)
                .WithMany()
                .HasForeignKey(e => e.TokenId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SignalCatalogEntryEntity>(entity =>
        {
            entity.ToTable("signal_catalog_entries", table =>
            {
                table.HasCheckConstraint(
                    "CK_signal_catalog_entries_name",
                    "\"Name\" ~ '^[a-z0-9][a-z0-9._-]{0,99}$'");
                table.HasCheckConstraint(
                    "CK_signal_catalog_entries_shape",
                    "((\"Status\" = 'active' AND \"ArchivedAt\" IS NULL) OR (\"Status\" = 'archived' AND \"ArchivedAt\" IS NOT NULL)) "
                    + "AND jsonb_typeof(\"Fields\") = 'array' AND jsonb_typeof(\"ThrowRoles\") = 'array'");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name)
                .HasMaxLength(SignalEventRules.MaxNameLength)
                .UseCollation("C")
                .IsRequired();
            entity.Property(e => e.Description).HasMaxLength(SignalCatalogEntryRules.MaxDescriptionLength);
            entity.Property(e => e.Fields).HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.ThrowRoles).HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.Status).HasMaxLength(16).IsRequired();
            entity.Property(e => e.CreatedBy).HasMaxLength(300);
            entity.Property(e => e.UpdatedBy).HasMaxLength(300);
            entity.HasIndex(e => e.Name).IsUnique();
        });

        modelBuilder.Entity<WorkflowDefinitionSignalNameEntity>(entity =>
        {
            entity.ToTable("workflow_definition_signal_names");
            entity.HasKey(e => new { e.WorkflowDefinitionId, e.NodeId });
            entity.Property(e => e.SignalName)
                .HasMaxLength(SignalEventRules.MaxNameLength)
                .UseCollation("C")
                .IsRequired();
            entity.Property(e => e.Usage).HasMaxLength(16).IsRequired();
            // No foreign key to the catalog: names without an entry are recorded too.
            entity.HasIndex(e => e.SignalName);
            entity.HasOne(e => e.WorkflowDefinition)
                .WithMany(e => e.SignalNames)
                .HasForeignKey(e => e.WorkflowDefinitionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SignalStartSubscriptionEntity>(entity =>
        {
            entity.ToTable("signal_start_subscriptions");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.WorkflowKey).HasMaxLength(300).IsRequired();
            entity.Property(e => e.SignalName)
                .HasMaxLength(SignalEventRules.MaxNameLength)
                .UseCollation("C")
                .IsRequired();
            entity.Property(e => e.SignalNodeName).HasMaxLength(300).IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            // One row per family and name. The freeze reads it by name, alone or with a
            // family; an operation that changes a default reads the family's rows.
            entity.HasIndex(e => new { e.SignalName, e.WorkflowKey }).IsUnique();
            entity.HasIndex(e => e.WorkflowKey);
            entity.HasOne(e => e.WorkflowDefinition)
                .WithMany()
                .HasForeignKey(e => new { e.WorkflowDefinitionId, e.WorkflowKey })
                .HasPrincipalKey(e => new { e.Id, e.WorkflowKey })
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SignalBroadcastEntity>(entity =>
        {
            entity.ToTable("signal_broadcasts", table =>
            {
                table.HasCheckConstraint(
                    "CK_signal_broadcasts_start_count",
                    "\"StartDeliveryCount\" BETWEEN 0 AND \"TotalDeliveryCount\"");
                table.HasCheckConstraint(
                    "CK_signal_broadcasts_status",
                    "\"Status\" IN ('delivering', 'completed', 'completedWithIssues', 'expired', 'cancelled')");
                // EVENT-04E: expired deliveries are part of the skipped ones, only a broadcast
                // with an expiry has them, and an expired broadcast has at least one.
                table.HasCheckConstraint(
                    "CK_signal_broadcasts_expiry",
                    SignalBroadcastExpiryCheck);
                // EVENT-04G raised the limit from 100,000 to SignalSettings.MaxSubscriptionsPerBroadcastCap
                // after every statement that touches a whole broadcast passed its gate at that size.
                table.HasCheckConstraint(
                    "CK_signal_broadcasts_counts",
                    "\"TotalDeliveryCount\" BETWEEN 0 AND 250000 "
                    + "AND \"DeliveredCount\" >= 0 AND \"SkippedCount\" >= 0 "
                    + "AND \"FailedCount\" >= 0 AND \"CancelledCount\" >= 0 "
                    + "AND \"DeliveredCount\" + \"SkippedCount\" + \"FailedCount\" + \"CancelledCount\" <= \"TotalDeliveryCount\"");
                table.HasCheckConstraint(
                    "CK_signal_broadcasts_payload",
                    "\"PayloadJson\" IS NULL OR (jsonb_typeof(\"PayloadJson\") = 'object' "
                    + $"AND octet_length(\"PayloadJson\"::text) <= {SignalConstraints.MaxPayloadBytes})");
                // A throw from a workflow names its instance and node and has no idempotency
                // key; a throw through the API names neither and starts a new chain.
                table.HasCheckConstraint(
                    "CK_signal_broadcasts_thrower",
                    "\"ThrownByKind\" IN ('user', 'client', 'instance') "
                    + "AND ((\"ThrownByKind\" = 'instance' AND \"ThrowerInstanceId\" IS NOT NULL AND \"ThrowerInstanceId\" > 0 AND \"ThrowerNodeId\" IS NOT NULL "
                    + "AND \"IdempotencyKey\" IS NULL AND \"AutomaticActivationCount\" >= 0) "
                    + "OR (\"ThrownByKind\" <> 'instance' AND \"ThrowerInstanceId\" IS NULL AND \"ThrowerNodeId\" IS NULL "
                    + "AND \"ThrowerNodeName\" IS NULL AND \"AutomaticActivationCount\" = 0))");
                table.HasCheckConstraint(
                    "CK_signal_broadcasts_terminal_time",
                    "(\"Status\" = 'delivering' AND \"CompletedAt\" IS NULL) OR "
                    + "(\"Status\" <> 'delivering' AND \"CompletedAt\" IS NOT NULL)");
                // A business-key or instance scope also records its family, so a null
                // WorkflowKey still means every workflow.
                table.HasCheckConstraint(
                    "CK_signal_broadcasts_scope",
                    "(\"BusinessKey\" IS NULL OR \"InstanceId\" IS NULL) "
                    + "AND ((\"BusinessKey\" IS NULL AND \"InstanceId\" IS NULL) OR \"WorkflowKey\" IS NOT NULL) "
                    + "AND (\"BusinessKey\" IS NULL OR \"BusinessKey\" <> '') "
                    + "AND (\"InstanceId\" IS NULL OR \"InstanceId\" > 0)");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.SignalName)
                .HasMaxLength(SignalEventRules.MaxNameLength)
                .UseCollation("C")
                .IsRequired();
            entity.Property(e => e.WorkflowKey).HasMaxLength(300);
            entity.Property(e => e.BusinessKey)
                .HasMaxLength(BusinessKeyRules.MaxLength)
                .UseCollation("C");
            entity.Property(e => e.PayloadJson).HasColumnType("jsonb");
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.RecipientsJson).HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.ThrownByKind).HasMaxLength(16).IsRequired();
            entity.Property(e => e.ThrownBy).HasMaxLength(300).IsRequired();
            entity.Property(e => e.ThrownByRolesJson).HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.ThrownByClaimsJson).HasColumnType("jsonb");
            entity.Property(e => e.IdempotencyKey)
                .HasMaxLength(SignalConstraints.MaxIdempotencyKeyLength)
                .UseCollation("C");
            entity.Property(e => e.ThrowerNodeName).HasMaxLength(300);
            entity.Property(e => e.AutomaticActivationCount).HasDefaultValue(0);
            entity.Property(e => e.StartDeliveryCount).HasDefaultValue(0);
            entity.Property(e => e.CancelledBy).HasMaxLength(300);
            entity.Property(e => e.CancellationReason).HasMaxLength(SignalConstraints.MaxReasonLength);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.ThrownByKind, e.ThrownBy, e.IdempotencyKey })
                .IsUnique()
                .HasFilter("\"IdempotencyKey\" IS NOT NULL");
            // Both open-broadcast budgets and the Worker's backlog gauge read only the
            // unfinished broadcasts.
            entity.HasIndex(e => e.ThrownByKind)
                .HasDatabaseName("IX_signal_broadcasts_open_thrower")
                .HasFilter("\"Status\" = 'delivering'");
            // The Worker's expiry sweep claims the delivering broadcasts whose expiry has
            // passed; the index is empty unless broadcasts with an expiry are delivering.
            entity.HasIndex(e => e.ExpiresAt)
                .HasDatabaseName("IX_signal_broadcasts_open_expiry")
                .HasFilter("\"Status\" = 'delivering' AND \"ExpiresAt\" IS NOT NULL");
            entity.Property(e => e.ExpiredCount).HasDefaultValue(0);
            entity.HasIndex(e => new { e.Status, e.UpdatedAt, e.Id });
            entity.HasIndex(e => new { e.SignalName, e.CreatedAt, e.Id });
            entity.HasIndex(e => new { e.ThrownByKind, e.ThrownBy, e.CreatedAt, e.Id });
        });

        modelBuilder.Entity<SignalDeliveryEntity>(entity =>
        {
            entity.ToTable("signal_deliveries", table =>
            {
                table.HasCheckConstraint(
                    "CK_signal_deliveries_status",
                    "\"Status\" IN ('pending', 'delivered', 'skipped', 'failed', 'cancelled')");
                table.HasCheckConstraint(
                    "CK_signal_deliveries_terminal_time",
                    "(\"Status\" = 'pending' AND \"CompletedAt\" IS NULL) OR "
                    + "(\"Status\" <> 'pending' AND \"CompletedAt\" IS NOT NULL)");
                table.HasCheckConstraint(
                    "CK_signal_deliveries_attempts",
                    "\"AttemptCount\" >= 0");
                // A wait names its subscription, instance, token, and activation. A start
                // names none of them until it is delivered, and then only its instance.
                table.HasCheckConstraint(
                    "CK_signal_deliveries_kind_shape",
                    SignalDeliveryKindShape);
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Kind).HasMaxLength(16).IsRequired().HasDefaultValue("wait");
            entity.Property(e => e.WorkflowKey).HasMaxLength(300).IsRequired();
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.ResultCode).HasMaxLength(64);
            entity.Property(e => e.ResultDescription)
                .HasMaxLength(SignalConstraints.MaxResultDescriptionLength);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.BroadcastId, e.SubscriptionId }).IsUnique();
            // One start per broadcast and family.
            entity.HasIndex(e => new { e.BroadcastId, e.WorkflowKey })
                .HasDatabaseName("IX_signal_deliveries_start")
                .IsUnique()
                .HasFilter("\"Kind\" = 'start'");
            entity.HasIndex(e => new { e.BroadcastId, e.WorkflowDefinitionId, e.Status, e.Id });
            entity.HasIndex(e => new { e.BroadcastId, e.Status, e.Id });
            entity.HasIndex(e => new { e.InstanceId, e.Id });
            entity.HasOne(e => e.Broadcast)
                .WithMany(e => e.Deliveries)
                .HasForeignKey(e => e.BroadcastId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SignalBroadcastJobEntity>(entity =>
        {
            entity.ToTable("signal_broadcast_jobs", table =>
            {
                table.HasCheckConstraint(
                    "CK_signal_broadcast_jobs_reason",
                    "\"Reason\" IN ('throw', 'retry')");
                // EVENT-04G: a job owns share ShareIndex of ShareCount of its definition's
                // deliveries; 0 of 1 is the whole definition.
                table.HasCheckConstraint(
                    "CK_signal_broadcast_jobs_share",
                    "\"ShareCount\" BETWEEN 1 AND 32 AND \"ShareIndex\" >= 0 AND \"ShareIndex\" < \"ShareCount\"");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Reason).HasMaxLength(16).IsRequired();
            entity.Property(e => e.RequestedBy).HasMaxLength(300).IsRequired();
            entity.Property(e => e.ShareIndex).HasDefaultValue(0);
            entity.Property(e => e.ShareCount).HasDefaultValue(1);
            entity.HasIndex(e => new { e.BroadcastId, e.Id });
            entity.HasIndex(e => e.OriginalJobId).IsUnique();
            entity.HasIndex(e => e.JobId)
                .IsUnique()
                .HasFilter("\"JobId\" IS NOT NULL");
            entity.HasOne(e => e.Broadcast)
                .WithMany(e => e.JobLinks)
                .HasForeignKey(e => e.BroadcastId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Job)
                .WithMany()
                .HasForeignKey(e => e.JobId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<WorkflowJobEntity>(entity =>
        {
            entity.ToTable("workflow_jobs", table =>
            {
                table.HasCheckConstraint(
                    "CK_workflow_jobs_status",
                    "\"Status\" IN ('queued', 'running', 'resultReady', 'retry', "
                    + "'completed', 'incident', 'cancelled', 'skipped')");
                table.HasCheckConstraint(
                    "CK_workflow_jobs_queue_class",
                    "\"QueueClass\" IN ('control', 'activity')");
                table.HasCheckConstraint(
                    "CK_workflow_jobs_attempts",
                    "\"AttemptCount\" >= 0 AND \"MaxAttempts\" > 0 AND \"AttemptCount\" <= \"MaxAttempts\"");
                table.HasCheckConstraint(
                    "CK_workflow_jobs_lease_shape",
                    "((\"Status\" IN ('running', 'resultReady') AND \"WorkerId\" IS NOT NULL "
                    + "AND \"LeaseToken\" IS NOT NULL AND \"LeaseExpiresAt\" IS NOT NULL) OR "
                    + "(\"Status\" NOT IN ('running', 'resultReady') AND \"WorkerId\" IS NULL "
                    + "AND \"LeaseToken\" IS NULL AND \"LeaseExpiresAt\" IS NULL))");
                table.HasCheckConstraint(
                    "CK_workflow_jobs_terminal_time",
                    "(\"Status\" IN ('completed', 'cancelled', 'skipped') AND \"CompletedAt\" IS NOT NULL) "
                    + "OR (\"Status\" NOT IN ('completed', 'cancelled', 'skipped') AND \"CompletedAt\" IS NULL)");
                table.HasCheckConstraint(
                    "CK_workflow_jobs_automatic_activation_count",
                    "\"AutomaticActivationCount\" >= 0");
                table.HasCheckConstraint(
                    "CK_workflow_jobs_conditional_boundary_occurrence",
                    "(\"ConditionalBoundarySubscriptionId\" IS NULL AND \"ConditionalBoundaryOccurrence\" IS NULL) OR "
                    + "(\"ConditionalBoundarySubscriptionId\" IS NOT NULL AND \"ConditionalBoundaryOccurrence\" > 0)");
                table.HasCheckConstraint("CK_workflow_jobs_automatic_item_shape",
                    "(\"AutomaticMultiInstanceItemId\" IS NULL AND \"Kind\" <> 'multiInstanceItem') OR "
                    + "(\"AutomaticMultiInstanceItemId\" IS NOT NULL AND \"Kind\" = 'multiInstanceItem' AND \"MultiInstanceExecutionId\" IS NOT NULL "
                    + "AND \"InstanceId\" IS NOT NULL AND \"TokenId\" IS NOT NULL AND \"UserTaskId\" IS NULL AND \"QueueClass\" = 'activity')");
                table.HasCheckConstraint("CK_workflow_jobs_automatic_control_shape",
                    "(\"Kind\" NOT IN ('multiInstanceDispatch', 'multiInstanceComplete') AND \"MultiInstanceControlGeneration\" IS NULL) OR "
                    + "(\"Kind\" IN ('multiInstanceDispatch', 'multiInstanceComplete') AND \"MultiInstanceControlGeneration\" IS NOT NULL AND \"MultiInstanceControlGeneration\" >= 0 "
                    + "AND \"MultiInstanceExecutionId\" IS NOT NULL AND \"InstanceId\" IS NOT NULL AND \"TokenId\" IS NOT NULL "
                    + "AND \"QueueClass\" = 'control' AND \"UserTaskId\" IS NULL)");
                // A call body's entry job belongs to its token before any body exists, so it
                // names no body, item, control generation, task, or invocation.
                table.HasCheckConstraint("CK_workflow_jobs_multi_instance_start_shape",
                    "\"Kind\" <> 'multiInstanceStart' OR (\"MultiInstanceExecutionId\" IS NULL "
                    + "AND \"AutomaticMultiInstanceItemId\" IS NULL AND \"MultiInstanceControlGeneration\" IS NULL "
                    + "AND \"InstanceId\" IS NOT NULL AND \"TokenId\" IS NOT NULL AND \"UserTaskId\" IS NULL "
                    + "AND \"CallInvocationId\" IS NULL AND \"QueueClass\" = 'control')");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.WorkflowKey).HasMaxLength(300).IsRequired();
            entity.Property(e => e.NodeName).HasMaxLength(300).IsRequired();
            entity.Property(e => e.NodeType).HasMaxLength(64).IsRequired();
            entity.Property(e => e.Kind).HasMaxLength(64).IsRequired();
            entity.Property(e => e.QueueClass).HasMaxLength(32).IsRequired();
            entity.Property(e => e.Phase).HasMaxLength(64).IsRequired();
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.AutomaticActivationCount).HasDefaultValue(0);
            entity.Property(e => e.FailureHandling).HasMaxLength(32).IsRequired();
            entity.Property(e => e.RetryDelays).HasColumnType("interval[]").IsRequired();
            entity.Property(e => e.PayloadJson).HasColumnType("jsonb");
            entity.Property(e => e.WorkerId).HasMaxLength(300);
            entity.Property(e => e.ResultJson).HasColumnType("jsonb");
            entity.Property(e => e.ErrorJson).HasColumnType("jsonb");
            entity.Property(e => e.LastFailureCode).HasMaxLength(100);
            entity.Property(e => e.LastFailureDescription).HasMaxLength(1000);
            entity.HasOne(e => e.AutomaticMultiInstanceItem).WithMany()
                .HasForeignKey(e => new { e.AutomaticMultiInstanceItemId, e.MultiInstanceExecutionId, e.InstanceId })
                .HasPrincipalKey(e => new { e.Id, e.MultiInstanceExecutionId, e.InstanceId })
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(e => e.AutomaticMultiInstanceItemId).IsUnique()
                .HasFilter("\"AutomaticMultiInstanceItemId\" IS NOT NULL");
            entity.HasIndex(e => new { e.MultiInstanceExecutionId, e.MultiInstanceControlGeneration }).IsUnique()
                .HasFilter("\"MultiInstanceControlGeneration\" IS NOT NULL");
            entity.HasIndex(e => e.MultiInstanceExecutionId).IsUnique()
                .HasDatabaseName("IX_workflow_jobs_automatic_control_slot")
                .HasFilter("\"Kind\" IN ('multiInstanceDispatch', 'multiInstanceComplete') AND \"Status\" NOT IN ('completed', 'cancelled', 'skipped')");
            // Named so it stays separate from the partial control-slot index above. It
            // supports the restrictive foreign key and body lookups for every job kind.
            entity.HasIndex(e => e.MultiInstanceExecutionId, "IX_workflow_jobs_MultiInstanceExecutionId");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.QueueClass, e.Priority, e.DueAt, e.Id })
                .HasDatabaseName("IX_workflow_jobs_runnable_class_priority_due")
                .IsDescending(false, true, false, false)
                .HasFilter("\"Status\" IN ('queued', 'retry')");
            entity.HasIndex(e => new { e.QueueClass, e.Status, e.LeaseExpiresAt, e.Id })
                .HasDatabaseName("IX_workflow_jobs_expired_lease_class")
                .HasFilter("\"Status\" IN ('running', 'resultReady') AND \"LeaseExpiresAt\" IS NOT NULL");
            // The earliest due time of queued jobs, for the Worker's wake-up and the queue
            // statistics (PERF-01): the index above leads with the queue class and priority, so
            // with 150,000 future timer jobs each poll read every job. AddQueuedJobDueIndex builds
            // it concurrently.
            entity.HasIndex(e => new { e.DueAt, e.Id }, "IX_workflow_jobs_queued_due")
                .HasFilter("\"Status\" IN ('queued', 'retry')");
            entity.HasIndex(e => new { e.InstanceId, e.Status, e.Id });
            entity.HasIndex(e => new { e.TokenId, e.Status, e.Id });
            entity.HasIndex(e => new { e.WorkflowDefinitionId, e.Status, e.Id });
            entity.HasIndex(e => new { e.UpdatedAt, e.Id })
                .HasDatabaseName("IX_workflow_jobs_updated_id")
                .IsDescending(true, true);
            entity.HasIndex(e => new { e.Status, e.UpdatedAt, e.Id })
                .HasDatabaseName("IX_workflow_jobs_status_updated_id")
                .IsDescending(false, true, true);
            entity.HasIndex(e => new { e.CompletedAt, e.Id })
                .HasFilter("\"Status\" IN ('completed', 'cancelled', 'skipped')");
            entity.HasIndex(e => new { e.TimerSubscriptionId, e.ScheduledOccurrenceAt })
                .IsUnique()
                .HasFilter("\"TimerSubscriptionId\" IS NOT NULL AND \"ScheduledOccurrenceAt\" IS NOT NULL");
            entity.HasIndex(e => new
                {
                    e.ConditionalBoundarySubscriptionId,
                    e.ConditionalBoundaryOccurrence
                })
                .IsUnique()
                .HasFilter(
                    "\"ConditionalBoundarySubscriptionId\" IS NOT NULL "
                    + "AND \"ConditionalBoundaryOccurrence\" IS NOT NULL");
            entity.HasIndex(e => new { e.CallInvocationId, e.Kind })
                .IsUnique()
                .HasFilter("\"CallInvocationId\" IS NOT NULL");
            entity.HasOne(e => e.CallInvocation)
                .WithMany()
                .HasForeignKey(e => e.CallInvocationId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.Jobs)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.WorkflowDefinition)
                .WithMany()
                .HasForeignKey(e => new { e.WorkflowDefinitionId, e.WorkflowKey })
                .HasPrincipalKey(e => new { e.Id, e.WorkflowKey })
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Token)
                .WithMany(e => e.Jobs)
                .HasForeignKey(e => e.TokenId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.MultiInstanceExecution)
                .WithMany()
                .HasForeignKey(e => e.MultiInstanceExecutionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.UserTask)
                .WithMany()
                .HasForeignKey(e => e.UserTaskId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.TimerSubscription)
                .WithMany(e => e.Jobs)
                .HasForeignKey(e => e.TimerSubscriptionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.ConditionalBoundarySubscription)
                .WithMany(e => e.Jobs)
                .HasForeignKey(e => e.ConditionalBoundarySubscriptionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Snapshot)
                .WithMany(e => e.Jobs)
                .HasForeignKey(e => e.SnapshotId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WorkflowJobAttemptEntity>(entity =>
        {
            entity.ToTable("workflow_job_attempts", table =>
            {
                table.HasCheckConstraint(
                    "CK_workflow_job_attempts_status",
                    "\"Status\" IN ('running', 'resultReady', 'completed', 'failed', "
                    + "'leaseLost', 'cancelled')");
                table.HasCheckConstraint(
                    "CK_workflow_job_attempts_number",
                    "\"AttemptNumber\" > 0 AND \"LeaseGeneration\" > 0");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.WorkerId).HasMaxLength(300);
            entity.Property(e => e.FailureCode).HasMaxLength(100);
            entity.Property(e => e.FailureDescription).HasMaxLength(1000);
            entity.HasIndex(e => new { e.JobId, e.AttemptNumber }).IsUnique();
            entity.HasIndex(e => new { e.JobId, e.Id });
            entity.HasOne(e => e.Job)
                .WithMany(e => e.Attempts)
                .HasForeignKey(e => e.JobId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkflowIncidentEntity>(entity =>
        {
            entity.ToTable("workflow_incidents", table =>
            {
                table.HasCheckConstraint(
                    "CK_workflow_incidents_status",
                    "\"Status\" IN ('open', 'resolved')");
                table.HasCheckConstraint(
                    "CK_workflow_incidents_resolution",
                    "(\"Status\" = 'open' AND \"ResolvedAt\" IS NULL AND \"ResolvedBy\" IS NULL) OR "
                    + "(\"Status\" = 'resolved' AND \"ResolvedAt\" IS NOT NULL AND \"ResolvedBy\" IS NOT NULL)");
                table.HasCheckConstraint(
                    "CK_workflow_incidents_job_identity",
                    "\"OriginalJobId\" > 0 AND (\"Status\" <> 'open' OR \"JobId\" IS NOT NULL)");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.WorkflowKey).HasMaxLength(300).IsRequired();
            entity.Property(e => e.NodeName).HasMaxLength(300).IsRequired();
            entity.Property(e => e.Type).HasMaxLength(100).IsRequired();
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.Summary).HasMaxLength(500).IsRequired();
            entity.Property(e => e.Details).HasMaxLength(4000);
            entity.Property(e => e.ResolvedBy).HasMaxLength(300);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => e.JobId);
            entity.HasIndex(e => new { e.OriginalJobId, e.Id });
            entity.HasIndex(e => new { e.JobId, e.Status })
                .IsUnique()
                .HasDatabaseName("IX_workflow_incidents_open_job")
                .HasFilter("\"Status\" = 'open'");
            entity.HasIndex(e => new { e.Status, e.UpdatedAt, e.Id });
            entity.HasIndex(e => new { e.InstanceId, e.Status, e.Id });
            entity.HasIndex(e => new { e.WorkflowDefinitionId, e.Status, e.Id });
            entity.HasIndex(e => new { e.ResolvedAt, e.Id })
                .HasFilter("\"Status\" = 'resolved'");
            entity.HasOne(e => e.Job)
                .WithMany(e => e.Incidents)
                .HasForeignKey(e => e.JobId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(e => e.Instance)
                .WithMany(e => e.Incidents)
                .HasForeignKey(e => e.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.WorkflowDefinition)
                .WithMany()
                .HasForeignKey(e => new { e.WorkflowDefinitionId, e.WorkflowKey })
                .HasPrincipalKey(e => new { e.Id, e.WorkflowKey })
                .OnDelete(DeleteBehavior.Restrict);
        });

        ConfigureLifecycleWebhooks(modelBuilder);
    }

    // Outbound lifecycle webhooks (INT-01). Runtime ids in events and deliveries are
    // immutable references, not foreign keys, so delivery survives runtime retention
    // and capture never waits on runtime rows; webhook structures use restrictive keys.
    private static void ConfigureLifecycleWebhooks(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<LifecycleEventEntity>(entity =>
        {
            entity.ToTable("lifecycle_events", table =>
            {
                table.HasCheckConstraint(
                    "CK_lifecycle_events_body",
                    $"octet_length(\"Body\") BETWEEN 2 AND {WebhookConstraints.MaxBodyBytes}");
                table.HasCheckConstraint("CK_lifecycle_events_schema_version", "\"SchemaVersion\" > 0");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.Type).HasMaxLength(64).IsRequired();
            entity.Property(e => e.SourceTable).HasMaxLength(64).IsRequired();
            entity.Property(e => e.WorkflowKey).HasMaxLength(WebhookConstraints.MaxWorkflowKeyLength);
            entity.Property(e => e.Body).HasColumnType("bytea").IsRequired();
            entity.Property(e => e.RecipientUserIds).HasColumnType("text[]").IsRequired().HasDefaultValueSql("'{}'::text[]");
            entity.Property(e => e.TargetRevisionIds).HasColumnType("bigint[]").IsRequired();
            entity.Property(e => e.RecordedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.RecordedAt, e.Id })
                .HasDatabaseName("IX_lifecycle_events_pending_fanout")
                .HasFilter("\"FanoutCompletedAt\" IS NULL");
            entity.HasIndex(e => new { e.OccurredAt, e.Id });
            entity.HasIndex(e => new { e.InstanceId, e.OccurredAt })
                .HasFilter("\"InstanceId\" IS NOT NULL");
            entity.HasIndex(e => new { e.SourceTable, e.SourceId });
        });

        modelBuilder.Entity<WebhookSubscriptionEntity>(entity =>
        {
            entity.ToTable("webhook_subscriptions", table =>
            {
                table.HasCheckConstraint(
                    "CK_webhook_subscriptions_state",
                    "\"State\" IN ('active', 'paused', 'archived')");
                table.HasCheckConstraint(
                    "CK_webhook_subscriptions_pause_reason",
                    "(\"State\" = 'paused' AND \"PauseReason\" IN ('administrator', 'receiverGone', 'receiverUnavailable')) OR "
                    + "(\"State\" <> 'paused' AND \"PauseReason\" IS NULL)");
                table.HasCheckConstraint(
                    "CK_webhook_subscriptions_archive",
                    "(\"State\" = 'archived' AND \"ArchivedAt\" IS NOT NULL AND \"ArchivedBy\" IS NOT NULL) OR "
                    + "(\"State\" <> 'archived' AND \"ArchivedAt\" IS NULL AND \"ArchivedBy\" IS NULL "
                    + "AND \"ArchiveSettledAt\" IS NULL)");
                table.HasCheckConstraint(
                    "CK_webhook_subscriptions_max_concurrency",
                    $"\"MaxConcurrency\" BETWEEN {WebhookConstraints.MinMaxConcurrency} AND {WebhookConstraints.MaxMaxConcurrency}");
                table.HasCheckConstraint("CK_webhook_subscriptions_revision", "\"Revision\" > 0");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.Name).HasMaxLength(WebhookConstraints.MaxNameLength).IsRequired();
            entity.Property(e => e.Description).HasMaxLength(WebhookConstraints.MaxDescriptionLength);
            entity.Property(e => e.State).HasMaxLength(32).IsRequired();
            entity.Property(e => e.PauseReason).HasMaxLength(32);
            entity.Property(e => e.CreatedBy).HasMaxLength(WebhookConstraints.MaxActorLength).IsRequired();
            entity.Property(e => e.UpdatedBy).HasMaxLength(WebhookConstraints.MaxActorLength).IsRequired();
            entity.Property(e => e.ArchivedBy).HasMaxLength(WebhookConstraints.MaxActorLength);
            entity.HasIndex(e => new { e.CreatedAt, e.Id });
            entity.HasIndex(e => e.State);
            // The capture triggers match active subscriptions' current revisions.
            entity.HasIndex(e => e.CurrentRevisionId)
                .HasDatabaseName("IX_webhook_subscriptions_active_revision")
                .HasFilter("\"State\" = 'active'");
            entity.HasOne(e => e.CurrentRevision)
                .WithMany()
                .HasForeignKey(e => e.CurrentRevisionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WebhookSubscriptionRevisionEntity>(entity =>
        {
            entity.ToTable("webhook_subscription_revisions", table =>
            {
                table.HasCheckConstraint(
                    "CK_webhook_subscription_revisions_event_types",
                    "cardinality(\"EventTypes\") > 0");
                table.HasCheckConstraint(
                    "CK_webhook_subscription_revisions_configuration_revision",
                    "\"ConfigurationRevision\" > 0");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.EndpointUrl).HasMaxLength(WebhookConstraints.MaxEndpointUrlLength).IsRequired();
            entity.Property(e => e.EventTypes).HasColumnType("text[]").IsRequired();
            entity.Property(e => e.WorkflowKey).HasMaxLength(WebhookConstraints.MaxWorkflowKeyLength);
            entity.Property(e => e.CreatedBy).HasMaxLength(WebhookConstraints.MaxActorLength).IsRequired();
            entity.HasIndex(e => new { e.SubscriptionId, e.ConfigurationRevision }).IsUnique();
            entity.HasIndex(e => e.EventTypes).HasMethod("gin");
            entity.HasOne(e => e.Subscription)
                .WithMany()
                .HasForeignKey(e => e.SubscriptionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WebhookSubscriptionDispatchStateEntity>(entity =>
        {
            entity.ToTable("webhook_subscription_dispatch_state", table =>
            {
                table.HasCheckConstraint(
                    "CK_webhook_subscription_dispatch_state_counters",
                    "\"ConsecutiveFailures\" >= 0 AND \"BackoffSeconds\" >= 0");
                table.HasCheckConstraint(
                    "CK_webhook_subscription_dispatch_state_backoff",
                    "(\"BackoffUntil\" IS NULL) = (\"BackoffStartedAt\" IS NULL)");
            });
            entity.HasKey(e => e.SubscriptionId);
            entity.Property(e => e.SubscriptionId).ValueGeneratedNever();
            entity.Property(e => e.LastOutcome).HasMaxLength(64);
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => e.LastAcquiredAt);
            entity.HasOne(e => e.Subscription)
                .WithOne()
                .HasForeignKey<WebhookSubscriptionDispatchStateEntity>(e => e.SubscriptionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WebhookSigningKeyEntity>(entity =>
        {
            entity.ToTable("webhook_signing_keys", table =>
            {
                table.HasCheckConstraint(
                    "CK_webhook_signing_keys_status",
                    "\"Status\" IN ('current', 'previous', 'revoked', 'expired', 'retired')");
                table.HasCheckConstraint(
                    "CK_webhook_signing_keys_overlap",
                    "\"Status\" <> 'previous' OR \"OverlapExpiresAt\" IS NOT NULL");
                table.HasCheckConstraint(
                    "CK_webhook_signing_keys_secret",
                    "(\"SecretRemovedAt\" IS NULL) = (\"ProtectedSecret\" IS NOT NULL) "
                    + "AND (\"ProtectedSecret\" IS NOT NULL OR \"Status\" NOT IN ('current', 'previous'))");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.ProtectedSecret).HasColumnType("bytea");
            entity.Property(e => e.Status).HasMaxLength(32).IsRequired();
            entity.Property(e => e.CreatedBy).HasMaxLength(WebhookConstraints.MaxActorLength).IsRequired();
            entity.Property(e => e.RevokedBy).HasMaxLength(WebhookConstraints.MaxActorLength);
            // One current and one previous key per subscription. Both indexes cover the same
            // column, so each needs its own name: an unnamed HasIndex on the same property
            // would configure one index twice.
            entity.HasIndex(e => e.SubscriptionId, "IX_webhook_signing_keys_current")
                .IsUnique()
                .HasFilter("\"Status\" = 'current'");
            entity.HasIndex(e => e.SubscriptionId, "IX_webhook_signing_keys_previous")
                .IsUnique()
                .HasFilter("\"Status\" = 'previous'");
            entity.HasIndex(e => new { e.SubscriptionId, e.CreatedAt });
            entity.HasIndex(e => e.RemoveSecretNotBefore)
                .HasDatabaseName("IX_webhook_signing_keys_pending_removal")
                .HasFilter("\"ProtectedSecret\" IS NOT NULL AND \"Status\" NOT IN ('current', 'previous')");
            entity.HasOne(e => e.Subscription)
                .WithMany()
                .HasForeignKey(e => e.SubscriptionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WebhookDeliveryEntity>(entity =>
        {
            entity.ToTable("webhook_deliveries", table =>
            {
                table.HasCheckConstraint(
                    "CK_webhook_deliveries_state",
                    "\"State\" IN ('pending', 'retryScheduled', 'delivering', 'succeeded', 'failed', 'discarded')");
                table.HasCheckConstraint(
                    "CK_webhook_deliveries_counters",
                    "\"RetryGeneration\" >= 1 AND \"GenerationAttempts\" >= 0 "
                    + "AND \"LifetimeAttempts\" >= \"GenerationAttempts\" AND \"LeaseGeneration\" >= 0 "
                    + "AND \"Revision\" > 0");
                table.HasCheckConstraint(
                    "CK_webhook_deliveries_lease",
                    "(\"State\" = 'delivering' AND \"LeaseToken\" IS NOT NULL AND \"LeaseOwner\" IS NOT NULL "
                    + "AND \"LeaseExpiresAt\" IS NOT NULL AND \"LeasedFromState\" IN ('pending', 'retryScheduled')) OR "
                    + "(\"State\" <> 'delivering' AND \"LeaseToken\" IS NULL AND \"LeaseOwner\" IS NULL "
                    + "AND \"LeaseExpiresAt\" IS NULL AND \"LeasedFromState\" IS NULL)");
                table.HasCheckConstraint(
                    "CK_webhook_deliveries_settlement",
                    "(\"State\" IN ('succeeded', 'discarded')) = (\"SettledAt\" IS NOT NULL)");
                table.HasCheckConstraint(
                    "CK_webhook_deliveries_failure",
                    "\"State\" <> 'failed' OR \"FailureCode\" IS NOT NULL");
                table.HasCheckConstraint(
                    "CK_webhook_deliveries_generation",
                    "(\"GenerationStartedAt\" IS NULL) = (\"DeadlineAt\" IS NULL)");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.EventType).HasMaxLength(64).IsRequired();
            entity.Property(e => e.WorkflowKey).HasMaxLength(WebhookConstraints.MaxWorkflowKeyLength);
            entity.Property(e => e.State).HasMaxLength(32).IsRequired();
            entity.Property(e => e.LeaseOwner).HasMaxLength(300);
            entity.Property(e => e.LeasedFromState).HasMaxLength(32);
            entity.Property(e => e.LastOutcome).HasMaxLength(64);
            entity.Property(e => e.FailureCode).HasMaxLength(64);
            entity.Property(e => e.RetryGeneration).HasDefaultValue(1);
            entity.Property(e => e.Revision).HasDefaultValue(1L);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.EventId, e.SubscriptionId }).IsUnique();
            entity.HasIndex(e => new { e.SubscriptionId, e.DueAt })
                .HasDatabaseName("IX_webhook_deliveries_due")
                .HasFilter("\"State\" IN ('pending', 'retryScheduled')");
            entity.HasIndex(e => new { e.SubscriptionId, e.LeaseExpiresAt })
                .HasDatabaseName("IX_webhook_deliveries_leases")
                .HasFilter("\"State\" = 'delivering'");
            entity.HasIndex(e => new { e.SubscriptionId, e.State });
            entity.HasIndex(e => new { e.SubscriptionId, e.OccurredAt, e.Id });
            entity.HasIndex(e => new { e.OccurredAt, e.Id });
            entity.HasIndex(e => new { e.RevisionId, e.State });
            entity.HasIndex(e => new { e.InstanceId, e.OccurredAt })
                .HasFilter("\"InstanceId\" IS NOT NULL");
            entity.HasIndex(e => new { e.SettledAt, e.Id })
                .HasDatabaseName("IX_webhook_deliveries_settled")
                .HasFilter("\"State\" IN ('succeeded', 'discarded')");
            entity.HasIndex(e => e.SubscriptionId)
                .HasDatabaseName("IX_webhook_deliveries_outstanding_test")
                .HasFilter("\"IsTest\" AND \"State\" IN ('pending', 'retryScheduled', 'delivering')");
            entity.HasOne(e => e.Event)
                .WithMany()
                .HasForeignKey(e => e.EventId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Subscription)
                .WithMany()
                .HasForeignKey(e => e.SubscriptionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.DestinationRevision)
                .WithMany()
                .HasForeignKey(e => e.RevisionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WebhookDeliveryAttemptEntity>(entity =>
        {
            entity.ToTable("webhook_delivery_attempts", table =>
            {
                table.HasCheckConstraint(
                    "CK_webhook_delivery_attempts_numbers",
                    "\"AttemptNumber\" > 0 AND \"RetryGeneration\" > 0 AND \"LeaseGeneration\" > 0");
                table.HasCheckConstraint(
                    "CK_webhook_delivery_attempts_completion",
                    "(\"CompletedAt\" IS NULL) = (\"Outcome\" IS NULL)");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.SigningKeyIds).HasColumnType("uuid[]").IsRequired().HasDefaultValueSql("'{}'::uuid[]");
            entity.Property(e => e.Outcome).HasMaxLength(64);
            entity.HasIndex(e => new { e.DeliveryId, e.AttemptNumber }).IsUnique();
            entity.HasOne(e => e.Delivery)
                .WithMany()
                .HasForeignKey(e => e.DeliveryId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WebhookManagementAuditEntity>(entity =>
        {
            entity.ToTable("webhook_management_audit");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Operation).HasMaxLength(64).IsRequired();
            entity.Property(e => e.Actor).HasMaxLength(WebhookConstraints.MaxActorLength).IsRequired();
            entity.Property(e => e.ChangesJson).HasColumnType("jsonb");
            entity.Property(e => e.OccurredAt).HasDefaultValueSql("now()");
            entity.HasIndex(e => new { e.SubscriptionId, e.Id });
            entity.HasIndex(e => new { e.OccurredAt, e.Id });
        });

        modelBuilder.Entity<WebhookDataProtectionKeyEntity>(entity =>
        {
            entity.ToTable("webhook_data_protection_keys");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Xml).IsRequired();
        });
    }
}
