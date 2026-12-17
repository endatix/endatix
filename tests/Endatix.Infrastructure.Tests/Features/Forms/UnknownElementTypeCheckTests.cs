using System.Text.Json;
using Ardalis.Specification;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Features.Forms;

namespace Endatix.Infrastructure.Tests.Features.Forms;

public sealed class UnknownElementTypeCheckTests
{
    [Fact]
    public async Task RunAsync_UnreadableCustomQuestion_SkipsItAndWarnsAboutTheUnknownType()
    {
        var questions = Substitute.For<IRepository<CustomQuestion>>();
        questions.ListAsync(Arg.Any<ISpecification<CustomQuestion, string>>(), Arg.Any<CancellationToken>())
            .Returns(["{", """{"name":"own","title":"Own"}"""]);
        var definition = JsonSerializer.SerializeToElement(new
        {
            elements = new[] { new { type = "own", name = "a" }, new { type = "missing", name = "b" } }
        });
        var input = new FormCheckInput(1, 2, 3, "hash", definition);

        var findings = await new UnknownElementTypeCheck(questions).RunAsync(input, TestContext.Current.CancellationToken);

        var finding = findings.Should().ContainSingle().Which;
        finding.Key.Should().Be("element/unknown-type:/elements/name:b/type");
        finding.Severity.Should().Be("warning");
        finding.Blocking.Should().BeFalse();
        finding.RequiresAck.Should().BeTrue();
    }
}
