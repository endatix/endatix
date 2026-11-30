using Ardalis.Specification;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Data;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Specifications;
using Endatix.Core.UseCases.Forms;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Repositories;

namespace Endatix.Infrastructure.Repositories
{
    public class FormsRepository : EfRepository<Form>, IFormsRepository
    {
        /// <summary>
        /// Rows per statement. Each soft-deleted row also takes key locks in the indexes on the columns the statement
        /// sets, so a batch stays well under the 5,000 locks of SQL Server's escalation.
        /// </summary>
        internal const int SubmissionDeleteBatch = 1000;

        private readonly IUnitOfWork _unitOfWork;
        private readonly AppDbContext _dbContext;
        private readonly IActorAccessor? _author;

        public FormsRepository(AppDbContext dbContext, IUnitOfWork unitOfWork, EndatixSpecificationEvaluator specificationEvaluator)
            : base(dbContext, specificationEvaluator)
        {
            _dbContext = dbContext;
            _unitOfWork = unitOfWork;
        }

        /// <summary>Resolves the author of a newly created draft in the requesting host.</summary>
        public FormsRepository(AppDbContext dbContext, IUnitOfWork unitOfWork, EndatixSpecificationEvaluator specificationEvaluator,
            IActorAccessor author) : this(dbContext, unitOfWork, specificationEvaluator) => _author = author;

        /// <inheritdoc/>
        protected override IQueryable<TResult> ApplySpecification<TResult>(ISpecification<Form, TResult> specification)
        {
            var projected = base.ApplySpecification(specification);
            if (specification is FormByIdWithSubmissionsCountSpec or FormsWithSubmissionsCountSpec &&
                projected is IQueryable<FormDto> forms)
            {
                return (IQueryable<TResult>)FormPublicationProjection.WithPublicationStatus(forms, _dbContext);
            }
            return projected;
        }

        public async Task<Form> CreateFormWithDefinitionAsync(Form form, FormDefinition formDefinition, CancellationToken cancellationToken = default)
        {
            try
            {
                await _unitOfWork.BeginTransactionAsync(cancellationToken);

                // Save form first
                await AddAsync(form, cancellationToken);
                await _unitOfWork.SaveChangesAsync(cancellationToken);

                AddInitialContent(form, formDefinition);
                form.RaiseCreated();
                await _unitOfWork.SaveChangesAsync(cancellationToken);

                await _unitOfWork.CommitTransactionAsync(cancellationToken);

                return form;
            }
            catch
            {
                await _unitOfWork.RollbackTransactionAsync(cancellationToken);
                _unitOfWork.ClearChangeTracker();
                throw;
            }
        }

        private void AddInitialContent(Form form, FormDefinition definition)
        {
            if (definition.IsDraft)
            {
                var (head, seed) = FormDraft.CreateInitial(form, definition.JsonData, _author?.Current ?? Actor.System);
                _dbContext.FormDrafts.Add(head);
                _dbContext.FormDraftOperations.Add(seed);
                return;
            }
            // Preserve explicitly live imports. The public create command always requests a draft.
            form.AddFormDefinition(definition);
            _dbContext.Set<FormDefinition>().Add(definition);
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
    }
}
