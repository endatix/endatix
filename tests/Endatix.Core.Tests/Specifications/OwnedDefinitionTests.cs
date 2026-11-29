using Endatix.Core.Entities;
using Endatix.Core.Specifications;
using Endatix.Core.UseCases.Forms;

namespace Endatix.Core.Tests.Specifications;

public sealed class OwnedDefinitionTests
{
    [Theory]
    [InlineData(10, 1, true)]
    [InlineData(20, 1, false)]
    [InlineData(10, 2, false)]
    public void Reads_UseTheFullOwnerOfTheSelectedDefinition(long storedForm, long storedTenant, bool owned)
    {
        var form = Form.Create(10, new FormCreateArgs(1, "Owner", IsEnabled: true));
        var definition = FormDefinition.Create(17, 1);
        form.AddFormDefinition(definition);
        // Detached materialization fixture: no database, request or history is modified.
        typeof(Form).GetProperty(nameof(Form.ActiveDefinitionId))!.SetValue(form, definition.Id);
        typeof(FormDefinition).GetProperty(nameof(FormDefinition.FormId))!.SetValue(definition, storedForm);
        typeof(TenantEntity).GetProperty(nameof(TenantEntity.TenantId))!.SetValue(definition, storedTenant);

        var locked = new FormSpecifications.OpenFormActiveDefinitionId(form.Id, form.TenantId);
        var recovery = new DefinitionByFormAndDefinitionIdSpec(form.Id, definition.Id);
        var reporting = new DefinitionByFormAndDefinitionIdSpec(form.Id, definition.Id, form.TenantId);
        Assert.Equal(owned ? definition : null, form.ActiveDefinition);
        Assert.Equal(owned ? definition.Id : (long?)null, locked.Evaluate([form]).SingleOrDefault());
        Assert.Equal(owned ? definition : null, recovery.Evaluate([form]).SingleOrDefault());
        Assert.Equal(owned ? definition : null, reporting.Evaluate([form]).SingleOrDefault());
        var edit = Assert.Single(new FormForMetadataEditSpec(form.Id).Evaluate([form]));
        Assert.Equal(owned ? definition.Id : (long?)null, edit.OwnedActiveDefinitionId);
        Assert.Empty(new DefinitionByFormAndDefinitionIdSpec(form.Id, definition.Id, 99).Evaluate([form]));
    }

    [Fact]
    public void AddFormDefinition_NewDefinition_HasOneOwnerBeforeKeysAreGenerated()
    {
        var first = Form.Create(new FormCreateArgs(1, "First"));
        var second = Form.Create(new FormCreateArgs(1, "Second"));
        var definition = new FormDefinition(1);
        first.AddFormDefinition(definition);

        Assert.Throws<InvalidOperationException>(() => second.AddFormDefinition(definition));
        Assert.Same(definition, first.ActiveDefinition);
        Assert.Null(second.ActiveDefinition);
    }

    [Fact]
    public void AddFormDefinition_AlreadyBoundToAnotherForm_LeavesBothAggregatesIntact()
    {
        var owner = Form.Create(10, new FormCreateArgs(1, "Owner"));
        var other = Form.Create(20, new FormCreateArgs(1, "Other"));
        var historical = FormDefinition.Create(17, owner.TenantId);
        owner.AddFormDefinition(historical, isActive: false);

        Assert.Throws<InvalidOperationException>(() => other.AddFormDefinition(historical));
        Assert.Equal(owner.Id, historical.FormId);
        Assert.Same(historical, Assert.Single(owner.FormDefinitions));
        Assert.Empty(other.FormDefinitions);
        Assert.Null(other.ActiveDefinition);
    }
}
