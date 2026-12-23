using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Flowbit.Service.Abstractions;
using Flowbit.Service.Ai;
using Flowbit.Service.Services;

namespace Flowbit.Service.DependencyInjection;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddServiceLayer(this IServiceCollection services)
    {
        services.TryAddSingleton(new ServiceTaskOptions());
        services.TryAddSingleton(new MessageDeliveryOptions());
        services.TryAddSingleton(new DurableProcessingOptions());
        services.AddScoped<AutomaticMultiInstanceCoordinator>();
        services.AddScoped<IAutomaticMultiInstanceQueryService, AutomaticMultiInstanceQueryService>();
        services.TryAddSingleton(new CallActivityOptions());
        services.TryAddSingleton(new WorkflowDiagnosticsOptions());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IConditionalEventDefinitionAnalyzer, ConditionalEventDefinitionAnalyzer>();
        services.TryAddSingleton<IConditionalEventDependencyPlanCache, ConditionalEventDependencyPlanCache>();
        services.TryAddSingleton<ISharedVariableAccessPlanCache, SharedVariableAccessPlanCache>();
        services.AddScoped<IInstanceVariableMutationTracker, InstanceVariableMutationTracker>();
        services.AddScoped<IWorkflowVariableStore, WorkflowVariableStore>();
        services.AddScoped<IWorkflowDefinitionValidator, WorkflowDefinitionValidator>();
        services.AddScoped<IWorkflowDefinitionService, WorkflowDefinitionService>();
        services.AddScoped<ISharedVariableService, SharedVariableService>();
        services.AddScoped<ISharedVariableClientService, SharedVariableClientService>();
        services.AddScoped<IWebhookManagementService, WebhookManagementService>();
        services.AddScoped<WorkflowEngineService>();
        services.AddScoped<IWorkflowEngineService>(provider =>
            provider.GetRequiredService<WorkflowEngineService>());
        services.AddScoped<IWorkflowInstanceQueryService, WorkflowInstanceQueryService>();
        services.AddScoped<IWorkflowInstanceProjectionService, WorkflowInstanceProjectionService>();
        services.AddScoped<IInstanceDiagramHistoryQueryService, InstanceDiagramHistoryQueryService>();
        services.AddScoped<IUserTaskRoleManagementService, UserTaskRoleManagementService>();
        services.AddScoped<IConditionalEventRuntimeCoordinator>(provider =>
            provider.GetRequiredService<WorkflowEngineService>());
        services.AddScoped<AdministrativeActionBatchService>();
        services.AddScoped<IAdministrativeActionBatchService>(provider =>
            provider.GetRequiredService<AdministrativeActionBatchService>());
        services.AddScoped<IInstanceAdministrativeActionService>(provider =>
            provider.GetRequiredService<AdministrativeActionBatchService>());
        services.AddScoped<IAdministrativeActionExecutor>(provider =>
            provider.GetRequiredService<WorkflowEngineService>());
        services.AddScoped<IAdministrativeActionBatchJobProcessor, AdministrativeActionBatchJobProcessor>();
        services.AddScoped<IInstanceVersionChangeBatchService, InstanceVersionChangeBatchService>();
        services.AddScoped<IInstanceVersionChangeBatchJobProcessor, InstanceVersionChangeBatchJobProcessor>();
        services.AddScoped<IInstanceVersionChangeBatchExecutor>(provider =>
            provider.GetRequiredService<WorkflowEngineService>());
        services.AddScoped<InstanceVariableUpdateService>();
        services.AddScoped<IInstanceVariableUpdateService>(provider =>
            provider.GetRequiredService<InstanceVariableUpdateService>());
        services.AddScoped<IInstanceVariableUpdateExecutor>(provider =>
            provider.GetRequiredService<InstanceVariableUpdateService>());
        services.AddScoped<IInstanceVariableUpdateBatchService, InstanceVariableUpdateBatchService>();
        services.AddScoped<IInstanceVariableUpdateBatchJobProcessor, InstanceVariableUpdateBatchJobProcessor>();
        services.AddScoped<SignalBroadcastWriter>();
        services.AddScoped<ISignalBroadcastService, SignalBroadcastService>();
        services.AddScoped<ISignalCatalogService, SignalCatalogService>();
        services.AddScoped<ISignalBroadcastJobProcessor, SignalBroadcastJobProcessor>();
        services.AddScoped<ISignalBroadcastExpirer, SignalBroadcastExpirer>();
        services.AddScoped<ISignalDeliveryExecutor>(provider =>
            provider.GetRequiredService<WorkflowEngineService>());
        services.AddScoped<IWorkflowJobProcessor, WorkflowJobProcessorRouter>();
        services.AddScoped<IWorkflowJobOperationsService, WorkflowJobOperationsService>();
        services.AddScoped<INodeExecutionQueryService, NodeExecutionQueryService>();
        services.AddScoped<IEngineSettingsService, EngineSettingsService>();
        services.AddScoped<AiModelSettingsService>();
        services.AddScoped<IAiModelSettingsService>(provider => provider.GetRequiredService<AiModelSettingsService>());
        services.AddScoped<IAiModelStore>(provider => provider.GetRequiredService<AiModelSettingsService>());
        services.AddScoped<IWorkflowSettingsService, WorkflowSettingsService>();
        services.AddScoped<IBusinessCalendarService, BusinessCalendarService>();
        services.AddScoped<IBusinessCalendarResolver, BusinessCalendarResolver>();
        services.AddScoped<ITimerSchedulePreviewService, TimerSchedulePreviewService>();
        services.AddScoped<IUserDelegationService, UserDelegationService>();
        return services;
    }
}
