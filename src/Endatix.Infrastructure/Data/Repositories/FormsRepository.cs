using Ardalis.Specification;
using Endatix.Core.Abstractions.Data;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Specifications;
using Endatix.Core.UseCases.Forms;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Repositories
{
    public class FormsRepository : EfRepository<Form>, IFormsRepository
    {
        /// <summary>
        /// Rows per statement. Each soft-deleted row also takes key locks in the indexes on the columns the statement
        /// sets, so a batch stays well under the 5,000 locks of SQL Server's escalation.
        /// </summary>
        internal const int SubmissionDeleteBatch = 1000;

        private const string SQL_SERVER_EXACT_COLLATION = "Latin1_General_100_BIN2";

        private readonly IUnitOfWork _unitOfWork;
        private readonly AppDbContext _dbContext;

        public FormsRepository(AppDbContext dbContext, IUnitOfWork unitOfWork, EndatixSpecificationEvaluator specificationEvaluator)
            : base(dbContext, specificationEvaluator)
        {
            _dbContext = dbContext;
            _unitOfWork = unitOfWork;
        }

        /// <inheritdoc/>
        /// <remarks>A projection marked <see cref="IReadsPublicationStatus"/> also reads each form's live number and draft state.</remarks>
        protected override IQueryable<TResult> ApplySpecification<TResult>(ISpecification<Form, TResult> specification)
        {
            var projected = base.ApplySpecification(specification);
            return specification is IReadsPublicationStatus && projected is IQueryable<FormDto> forms
                ? (IQueryable<TResult>)FormPublicationProjection.WithPublicationStatus(forms, _dbContext)
                : projected;
        }

        public async Task<Form> CreateFormWithDefinitionAsync(Form form, FormDefinition formDefinition, CancellationToken cancellationToken = default)
        {
            try
            {
                await _unitOfWork.BeginTransactionAsync(cancellationToken);

                // Save form first
                await AddAsync(form, cancellationToken);
                await _unitOfWork.SaveChangesAsync(cancellationToken);

                // Add and save form definition
                form.AddFormDefinition(formDefinition);
                _dbContext.Set<FormDefinition>().Add(formDefinition);
                // Raise form.created now — after the active definition is set, before this save — so the outbox
                // captures it atomically in THIS transaction with a populated activeDefinitionId.
                form.RaiseCreated();
                await _unitOfWork.SaveChangesAsync(cancellationToken);

                await _unitOfWork.CommitTransactionAsync(cancellationToken);

                return form;
            }
            catch
            {
                await _unitOfWork.RollbackTransactionAsync(cancellationToken);
                throw;
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// In batches of <see cref="SubmissionDeleteBatch"/>, all in the caller's transaction. A batch locks at most that
        /// many rows, with their index entries, so on SQL Server no statement reaches the 5,000 locks at which it
        /// escalates to a lock on the whole Submissions table, which would hold up every tenant until the deletion
        /// commits. The row locks the batches keep until then are on this form's submissions only, which no other
        /// writer may change once the form is being deleted.
        /// </remarks>
        public async Task DeleteSubmissionsAsync(Form form, CancellationToken cancellationToken)
        {
            try
            {
                await _dbContext.Submissions
                    .Where(submission => submission.TenantId == form.TenantId && submission.FormId == form.Id)
                    .SoftDeleteInBatchesAsync(SubmissionDeleteBatch, cancellationToken);
            }
            catch (Exception exception) when (DatabaseDeadlocks.IsVictim(exception))
            {
                throw DatabaseDeadlocks.Victim(exception);
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// A response from before 0.7.0 has no submitter record. It counts for the record on this form with its account id
        /// (<see cref="Submitter.AccountId"/>), and under that id when there is none.
        /// SQL Server compares under a binary collation, so two submitters whose ids differ only in case stay two, as on
        /// PostgreSQL. It still ignores trailing spaces.
        /// </remarks>
        public Task<int> CountPeopleWithSeveralResponsesAsync(long formId, CancellationToken cancellationToken)
        {
            var real = _dbContext.Submissions
                .Where(submission => submission.FormId == formId && !submission.IsTestSubmission);
            var later = Exact(real.Where(submission => submission.SubmitterId != null).Select(submission => submission.SubmittedBy));
            var earlier = Exact(real.Where(submission => submission.SubmitterId == null).Select(submission => submission.SubmittedBy));
            var records = real
                .Where(submission => submission.Submitter != null && submission.Submitter.AuthProvider != Submitter.INTEGRATION_PROVIDER)
                .GroupBy(submission => submission.Submitter!.AppUserId != null
                    ? submission.Submitter.AppUserId.Value.ToString()
                    : submission.Submitter.ExternalSubjectId)
                .Select(account => new { AccountId = account.Key, SubmittedBy = account.Min(submission => submission.SubmittedBy) });
            var attached =
                from accountId in earlier
                join record in records on accountId equals record.AccountId into matches
                from record in matches.DefaultIfEmpty()
                select record.SubmittedBy ?? accountId;
            return later.Concat(attached)
                .Where(submitter => !string.IsNullOrWhiteSpace(submitter))
                .GroupBy(submitter => submitter)
                .Where(responses => responses.Count() > 1)
                .CountAsync(cancellationToken);
        }

        private IQueryable<string?> Exact(IQueryable<string?> ids) => _dbContext.Database.IsSqlServer()
            ? ids.Select(id => EF.Functions.Collate(id, SQL_SERVER_EXACT_COLLATION))
            : ids;
    }
}
