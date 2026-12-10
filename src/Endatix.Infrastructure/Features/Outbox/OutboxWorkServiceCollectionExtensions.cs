using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.Outbox;

/// <summary>
/// Registers a module's outbox work: the inline handler the relay runs, the same work as a background job, and the
/// subscriptions that enqueue it. Which one delivers is the relay's switch (<c>Endatix:Outbox:DeliverToJobQueue</c>).
/// </summary>
public static class OutboxWorkServiceCollectionExtensions
{
    /// <summary>
    /// The retry policy of one short outbox update, used when <see cref="AddOutboxWork{TWork}"/> gets no defaults.
    /// </summary>
    public static BackgroundJobTypeDefaults DefaultJob { get; } = new()
    {
        MaxAttempts = 5,
        MaxRuntimeMinutes = 10,
        BackoffBaseSeconds = 10,
        BackoffCapSeconds = 600,
        RetentionDays = 3,
        MaxConcurrency = 2,
    };

    /// <summary>
    /// Registers <typeparamref name="TWork"/> as an inline handler, its job keyed by <typeparamref name="TWork"/>'s
    /// <see cref="IOutboxWork{TSelf}.JobType"/> with <paramref name="defaults"/>, and a job subscription for every
    /// event type in <see cref="IOutboxWork{TSelf}.HandledEventTypes"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="defaults">The job's retry policy. Omitted uses <see cref="DefaultJob"/>.</param>
    /// <param name="appLevelTenant">
    /// Reads the job's tenant from an app-level row, whose stored tenant is none. Omitted, the row carries the tenant.
    /// An <see cref="OutboxPermanentFailureException"/> thrown here fails the job at once, and when the relay enqueues
    /// it fails the outbox row at once, for every subscriber, since no job can be enqueued for this one. Use it when the
    /// work belongs to the tenant the row's payload names; work that belongs to no tenant registers with
    /// <see cref="AddAppLevelOutboxWork{TWork}"/> instead.
    /// </param>
    /// <param name="onlyWhen">
    /// Enqueues no job when this returns false, so a frequent event that rarely needs the work adds no empty jobs.
    /// A throw other than cancellation still enqueues the job. The relay calls this static predicate and does not
    /// resolve <typeparamref name="TWork"/>.
    /// </param>
    public static IServiceCollection AddOutboxWork<TWork>(
        this IServiceCollection services,
        BackgroundJobTypeDefaults? defaults = null,
        Func<IOutboxMessage, long>? appLevelTenant = null,
        Func<IOutboxMessage, bool>? onlyWhen = null)
        where TWork : class, IOutboxWork<TWork> =>
        services.AddWork<TWork>(defaults, new OutboxWorkRegistration<TWork>(appLevelTenant, onlyWhen));

    /// <summary>
    /// Registers <typeparamref name="TWork"/> like <see cref="AddOutboxWork{TWork}"/>, and enqueues its job only for a
    /// message <typeparamref name="TFilter"/> says may need it, so a tenant that does not use the work gets no jobs.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="defaults">The job's retry policy. Omitted uses <see cref="DefaultJob"/>.</param>
    internal static IServiceCollection AddOutboxWork<TWork, TFilter>(
        this IServiceCollection services,
        BackgroundJobTypeDefaults? defaults = null)
        where TWork : class, IOutboxWork<TWork>
        where TFilter : class, IOutboxWorkFilter<TWork>
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddWork<TWork>(
            defaults, new OutboxWorkRegistration<TWork>(readTenant: null, onlyWhen: null) { Filtered = true });
        return services.AddScoped<IOutboxWorkFilter<TWork>, TFilter>();
    }

    /// <summary>
    /// Registers <typeparamref name="TWork"/> like <see cref="AddOutboxWork{TWork}"/>, as work that belongs to no
    /// tenant: each app-level row (one whose stored tenant is none) becomes a system job, and a row that names a
    /// tenant fails the publish, whether the relay runs the work inline or enqueues it, unless
    /// <paramref name="onlyWhen"/> skips it. <paramref name="onlyWhen"/> is applied before that check, so app-level
    /// work can share an event type with tenant work by filtering out tenant rows.
    /// </summary>
    /// <remarks>
    /// Use it for work that has no tenant, such as work that comes before its tenant exists. Work on an app-level row
    /// that belongs to the tenant the row's payload names uses <see cref="AddOutboxWork{TWork}"/> with
    /// <c>appLevelTenant</c> instead. Before switching existing work here, let its outbox rows and in-flight jobs
    /// drain: a tenant job of work registered here fails at once.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="defaults">The job's retry policy. Omitted uses <see cref="DefaultJob"/>.</param>
    /// <param name="onlyWhen">As on <see cref="AddOutboxWork{TWork}"/>.</param>
    public static IServiceCollection AddAppLevelOutboxWork<TWork>(
        this IServiceCollection services,
        BackgroundJobTypeDefaults? defaults = null,
        Func<IOutboxMessage, bool>? onlyWhen = null)
        where TWork : class, IOutboxWork<TWork> =>
        services
            .AddSingleton(new AppLevelOutboxWork(typeof(TWork), onlyWhen))
            .AddWork<TWork>(defaults, new OutboxWorkRegistration<TWork>(readTenant: null, onlyWhen, appLevel: true));

    private static IServiceCollection AddWork<TWork>(
        this IServiceCollection services,
        BackgroundJobTypeDefaults? defaults,
        OutboxWorkRegistration<TWork> registration)
        where TWork : class, IOutboxWork<TWork>
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(RegistersInline<TWork>))
        {
            throw new InvalidOperationException(
                $"The outbox handler {typeof(TWork).FullName} is already registered; register it once, so it runs once.");
        }

        // Registered as itself too, so a job in the same scope reuses the very same work.
        services.AddScoped<TWork>();
        services.AddScoped<IOutboxIntegrationEventHandler>(provider => provider.GetRequiredService<TWork>());
        services.AddBackgroundJobHandler<OutboxJobHandler<TWork>, OutboxMessageJob<TWork>>(defaults ?? DefaultJob);
        services.TryAddScoped<OutboxJobMessages>();
        services.AddSingleton(registration);

        foreach (var eventType in TWork.HandledEventTypes)
        {
            var source = new OutboxSubscriptionServiceCollectionExtensions.SubscriptionSource(
                eventType,
                registration.ReadTenant is { } readTenant ? TenantOrNone(readTenant) : null,
                typeof(TWork),
                registration.AppLevel,
                registration.OnlyWhen);
            if (registration.OnlyWhen is null && !registration.Filtered)
            {
                services.AddJobSubscription(source, message => new OutboxMessageJob<TWork>(message.Id));
            }
            else
            {
                services.AddExpandingJobSubscription<OutboxMessageJob<TWork>, OutboxWorkExpander<TWork>>(source);
            }
        }

        return services;
    }

    private static bool RegistersInline<TWork>(ServiceDescriptor descriptor) =>
        descriptor.ServiceType == typeof(TWork)
        || (descriptor.ServiceType == typeof(IOutboxIntegrationEventHandler)
            && !descriptor.IsKeyedService
            && descriptor.ImplementationType == typeof(TWork));

    // An unreadable tenant resolves to none, which fails the publish, so the relay retries and then fails the message
    // rather than writing a job without a tenant.
    private static Func<IOutboxMessage, long> TenantOrNone(Func<IOutboxMessage, long> readTenant) => message =>
    {
        try
        {
            return readTenant(message);
        }
        catch (Exception exception) when (OutboxWorkReader.IsUnreadable(exception))
        {
            return 0;
        }
    };
}

/// <summary>The input of an outbox work's job: the outbox message whose event it processes.</summary>
internal sealed record OutboxMessageJob<TWork>(long OutboxMessageId) : IBackgroundJobPayload
    where TWork : class, IOutboxWork<TWork>
{
    public static string JobType => TWork.JobType;
}

/// <summary>An outbox work registered app-level, which inline delivery runs on app-level messages only.</summary>
internal sealed record AppLevelOutboxWork(Type WorkType, Func<IOutboxMessage, bool>? OnlyWhen);

/// <summary>The one rule for a work's <c>onlyWhen</c> before its scope is known.</summary>
internal static class OutboxWorkFilter
{
    /// <summary>
    /// Whether the work skips <paramref name="message"/>: only a predicate that returns false skips. One that throws
    /// leaves the message to the work, which then fails on its own, as the expander does.
    /// </summary>
    public static bool Skips(Func<IOutboxMessage, bool>? onlyWhen, IOutboxMessage message)
    {
        if (onlyWhen is null)
        {
            return false;
        }

        try
        {
            return !onlyWhen(message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return false;
        }
    }
}

/// <summary>What one work's registration told its job and its relay filter.</summary>
internal sealed class OutboxWorkRegistration<TWork>(
    Func<IOutboxMessage, long>? readTenant,
    Func<IOutboxMessage, bool>? onlyWhen,
    bool appLevel = false)
    where TWork : class, IOutboxWork<TWork>
{
    public Func<IOutboxMessage, long>? ReadTenant { get; } = readTenant;

    /// <summary>Whether the work runs as a system job on app-level rows.</summary>
    public bool AppLevel { get; } = appLevel;

    public Func<IOutboxMessage, bool>? OnlyWhen { get; } = onlyWhen;

    /// <summary>Whether an <see cref="IOutboxWorkFilter{TWork}"/> decides which messages get a job.</summary>
    public bool Filtered { get; init; }

    public string JobType => TWork.JobType;
}

/// <summary>Subscribes the job of <typeparamref name="TWork"/> only for a message that may need its work.</summary>
internal sealed partial class OutboxWorkExpander<TWork>(
    OutboxWorkRegistration<TWork> registration,
    IEnumerable<IOutboxWorkFilter<TWork>> filters,
    ILogger<OutboxWorkExpander<TWork>> logger) : IOutboxSubscriberExpander<OutboxMessageJob<TWork>>
    where TWork : class, IOutboxWork<TWork>
{
    public async Task<IReadOnlyList<OutboxSubscriber<OutboxMessageJob<TWork>>>> ExpandAsync(
        IOutboxMessage message,
        long tenantId,
        CancellationToken cancellationToken)
    {
        return MayNeedWork(message) && (!registration.Filtered || await FiltersPassAsync(message, tenantId, cancellationToken))
            ? [new OutboxSubscriber<OutboxMessageJob<TWork>>(registration.JobType, new OutboxMessageJob<TWork>(message.Id))]
            : [];
    }

    private async Task<bool> FiltersPassAsync(IOutboxMessage message, long tenantId, CancellationToken cancellationToken)
    {
        foreach (var filter in filters)
        {
            if (!await PassesAsync(
                    () => filter.MayNeedWorkAsync(message, tenantId, cancellationToken), message, cancellationToken))
            {
                return false;
            }
        }

        return true;
    }

    // As with onlyWhen, a filter that throws enqueues the job, which then reads again and retries on its own. Only the
    // relay's own cancellation stops the publish; a filter's own timeout is a failure like any other.
    private async Task<bool> PassesAsync(
        Func<Task<bool>> askFilter, IOutboxMessage message, CancellationToken cancellationToken)
    {
        try
        {
            return await askFilter();
        }
        catch (Exception exception) when (
            exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogFilterFailed(logger, typeof(TWork).Name, message.Id, registration.JobType, exception);
            return true;
        }
    }

    // Whatever the predicate throws, the job is enqueued and fails on its own, so one work's bad read never blocks
    // the message's other subscribers.
    private bool MayNeedWork(IOutboxMessage message)
    {
        if (registration.OnlyWhen is not { } onlyWhen)
        {
            return true;
        }

        try
        {
            return onlyWhen(message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogReadFailed(logger, typeof(TWork).Name, message.Id, registration.JobType, exception);
            return true;
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        EventName = "OutboxWorkReadFailed",
        Message = "Outbox work {Work} could not read message {OutboxMessageId}; its {JobType} job is enqueued to fail on its own")]
    private static partial void LogReadFailed(
        ILogger logger,
        string work,
        long outboxMessageId,
        string jobType,
        Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        EventName = "OutboxWorkFilterFailed",
        Message = "The filter of outbox work {Work} failed for message {OutboxMessageId}; its {JobType} job is enqueued anyway and checks again when it runs")]
    private static partial void LogFilterFailed(
        ILogger logger,
        string work,
        long outboxMessageId,
        string jobType,
        Exception exception);
}
