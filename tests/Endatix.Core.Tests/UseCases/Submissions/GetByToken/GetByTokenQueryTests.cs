using Endatix.Core.UseCases.Submissions.GetByToken;
using FluentAssertions;
using static Endatix.Core.Tests.ErrorMessages;
using static Endatix.Core.Tests.ErrorType;

namespace Endatix.Core.Tests.UseCases.Submissions.GetByToken;

public class GetByTokenQueryTests
{
    private const string PERMISSION = "access.authenticated";

    [Fact]
    public void Constructor_NegativeOrZeroFormId_ThrowsArgumentException()
    {
        // Arrange
        var formId = -1;
        var token = "valid-token";

        // Act
        Action act = () => _ = new GetByTokenQuery(formId, token, PERMISSION);

        // Assert
        act.Should().Throw<ArgumentException>()
            .WithMessage(GetErrorMessage(nameof(formId), ZeroOrNegative));
    }

    [Fact]
    public void Constructor_NullToken_ThrowsArgumentException()
    {
        // Arrange
        var formId = 1;
        string? token = null;

        // Act
        Action act = () => _ = new GetByTokenQuery(formId, token!, PERMISSION);

        // Assert
        act.Should().Throw<ArgumentException>()
            .WithMessage(GetErrorMessage(nameof(token), Null));
    }

    [Fact]
    public void Constructor_EmptyToken_ThrowsArgumentException()
    {
        // Arrange
        var formId = 1;
        var token = string.Empty;

        // Act
        Action act = () => _ = new GetByTokenQuery(formId, token, PERMISSION);

        // Assert
        act.Should().Throw<ArgumentException>()
            .WithMessage(GetErrorMessage(nameof(token), Empty));
    }

    [Fact]
    public void Constructor_ValidParameters_SetsPropertiesCorrectly()
    {
        // Arrange
        var formId = 1;
        var token = "valid-token";

        // Act
        var query = new GetByTokenQuery(formId, token, PERMISSION);

        // Assert
        query.FormId.Should().Be(formId);
        query.Token.Should().Be(token);
        query.RequiredPermission.Should().Be(PERMISSION);
    }

    [Fact]
    public void Constructor_EmptyRequiredPermission_ThrowsArgumentException()
    {
        // Arrange
        var requiredPermission = string.Empty;

        // Act
        Action act = () => _ = new GetByTokenQuery(1, "valid-token", requiredPermission);

        // Assert
        act.Should().Throw<ArgumentException>()
            .WithMessage(GetErrorMessage(nameof(requiredPermission), Empty));
    }
}
