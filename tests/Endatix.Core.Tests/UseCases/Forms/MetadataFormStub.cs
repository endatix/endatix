using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.UseCases.Forms;

namespace Endatix.Core.Tests.UseCases.Forms;

internal static class MetadataFormStub
{
    internal static void ReturnsMetadataForm(this IRepository<Form> repository, Form? form)
    {
        Form[] rows = form is null ? [] : [form];
        repository.SingleOrDefaultAsync(Arg.Any<FormForMetadataEditSpec>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<FormForMetadataEditSpec>().Evaluate(rows).SingleOrDefault());
    }
}
