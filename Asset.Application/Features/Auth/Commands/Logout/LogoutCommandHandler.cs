#region
using Asset.Application.Interfaces.Comman;
using MediatR;
#endregion

namespace Asset.Application.Features.Auth.Commands.Logout;
public class LogoutCommandHandler : IRequestHandler<LogoutCommand>
{
    #region Fields
    private readonly IRefreshTokenRepository _refreshTokens;  // Get refresh Tokens from database
    private readonly ITokenHasher _tokenHasher;               // the database stores the HASH of the token, never the token itself
    private readonly IUnitOfWork _unitOfWork;
    #endregion

    #region Constructor
    public LogoutCommandHandler(IRefreshTokenRepository refreshTokens, ITokenHasher tokenHasher, IUnitOfWork unitOfWork)
    {
        _refreshTokens = refreshTokens;
        _tokenHasher = tokenHasher;
        _unitOfWork = unitOfWork;
    }
    #endregion

    public async Task Handle(LogoutCommand request, CancellationToken cancellationToken)
    {
        // Login and Refresh save Hash(token), so Logout must hash too before searching.
        // (Searching with the raw token never found a row, so IsRevoked always stayed false.)
        var tokenHash = _tokenHasher.Hash(request.RefreshToken);
        var stored = await _refreshTokens.GetByTokenHashAsync(tokenHash, cancellationToken);

        // Unknown or already revoked: nothing to do. Still 204, so the caller learns nothing about the token.
        // No "is this the current user's token?" check: Logout is [AllowAnonymous] (like Refresh),
        // so there is no current user - having the refresh token IS the proof of ownership.
        if (stored is null || stored.IsRevoked)
            return;

        stored.IsRevoked = true;
        await _unitOfWork.SaveChangesAsync(cancellationToken);
    }
}
