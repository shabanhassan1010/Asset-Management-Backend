#region
using Asset.Application.Features.Auth.Commands.Logout;
using Asset.Application.Interfaces.Comman;
using FluentAssertions;
using Moq;
using RefreshTokenEntity = Asset.Domain.Identity.RefreshToken;
#endregion

namespace Asset.XUnitTest.ApplicationTests.Logout.Commands
{
    public class LogoutCommandHandlerTests
    {
        #region Setup
        private readonly Mock<IRefreshTokenRepository> _refreshTokensMock = new();
        private readonly Mock<ITokenHasher> _tokenHasherMock = new();
        private readonly Mock<IUnitOfWork> _unitOfWorkMock = new();

        private readonly LogoutCommandHandler _handler;
        private readonly CancellationToken _ct = CancellationToken.None;

        // What the browser sends, and what the database stores (the hash of it).
        private const string RawToken = "raw-refresh-token";
        private const string TokenHash = "hashed-refresh-token";

        public LogoutCommandHandlerTests()
        {
            _tokenHasherMock.Setup(x => x.Hash(RawToken)).Returns(TokenHash);

            _handler = new LogoutCommandHandler(_refreshTokensMock.Object, _tokenHasherMock.Object, _unitOfWorkMock.Object);
        }

        private static RefreshTokenEntity StoredToken(bool isRevoked = false) => new()
        {
            Id = 1,
            UserId = "user-1",
            TokenHash = TokenHash,
            IsRevoked = isRevoked,
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        };
        #endregion

        [Fact]
        public async Task Logout_Should_Look_Up_The_Hash_And_Revoke_The_Token()
        {
            // Arrange: the repository only knows the HASH, exactly like the database.
            var stored = StoredToken();
            _refreshTokensMock.Setup(x => x.GetByTokenHashAsync(TokenHash, _ct)).ReturnsAsync(stored);

            // Act: the request carries the RAW token, exactly like the browser sends it.
            await _handler.Handle(new LogoutCommand(RawToken), _ct);

            // Assert
            stored.IsRevoked.Should().BeTrue();
            _refreshTokensMock.Verify(x => x.GetByTokenHashAsync(RawToken, It.IsAny<CancellationToken>()), Times.Never);
            _unitOfWorkMock.Verify(x => x.SaveChangesAsync(_ct), Times.Once);
        }

        [Fact]
        public async Task Logout_Should_DoNothing_When_Token_DoesNotExist()
        {
            _refreshTokensMock.Setup(x => x.GetByTokenHashAsync(TokenHash, _ct)).ReturnsAsync((RefreshTokenEntity?)null);

            await _handler.Handle(new LogoutCommand(RawToken), _ct);

            _unitOfWorkMock.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task Logout_Should_DoNothing_When_Token_IsAlreadyRevoked()
        {
            _refreshTokensMock.Setup(x => x.GetByTokenHashAsync(TokenHash, _ct)).ReturnsAsync(StoredToken(isRevoked: true));

            await _handler.Handle(new LogoutCommand(RawToken), _ct);

            _unitOfWorkMock.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
        }
    }
}
