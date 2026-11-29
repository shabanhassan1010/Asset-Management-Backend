#region
using Asset.Application.Bases;
using Asset.Application.Common.Caching;
using Asset.Application.Common.Responses;
using Asset.Application.Features.Assets.Commands.CommandModels;
using Asset.Application.Features.Assets.Commands.CommandResponse;
using Asset.Application.Interfaces.Comman;
using Asset.Application.Interfaces.Repository;
using Asset.Application.Resources;
using Asset.Domain.Enum;
using Asset.Domain.Exceptions;
using AutoMapper;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using System.Net.Http.Headers;
using AssetEntity = Asset.Domain.Models.Asset;
#endregion

namespace Asset.Application.Features.Assets.Commands.CommandHandlers
{
    public class AssetCommandHandler : BaseResponseHandler, IRequestHandler<CreateAssetCommandModel, ApiResponse<CreateAssetResponseDto>>,
                                                            IRequestHandler<UpdateAssetCommandModel, ApiResponse<UpdateAssetResponseDto>>,
                                                            IRequestHandler<RetireAssetCommandModel, ApiResponse<RetireAssetResponseDto>>
    {
        #region Fields
        private readonly ICurrentUserService _currentUser;
        private readonly IUnitOfWork _unitOfWork;
        private readonly ICacheService _cache;
        private readonly IMapper _mapper;
        #endregion

        #region Constructor
        public AssetCommandHandler(ICurrentUserService currentUser, IUnitOfWork unitOfWork, ICacheService cache,
                                   IMapper mapper, IStringLocalizer<SharedResources> localizer) : base(localizer)
        {
            _currentUser = currentUser;
            _unitOfWork = unitOfWork;
            _cache = cache;
            _mapper = mapper;
        }
        #endregion

        #region Methods
        public async Task<ApiResponse<CreateAssetResponseDto>> Handle(CreateAssetCommandModel request, CancellationToken cancellationToken)
        {
            // The database has a unique index on AssetCode. We check here first so the user gets a clear message instead of a raw SqlException
            var codeExists = await _unitOfWork.Assets.AnyAsync(a => a.AssetCode == request.AssetCode, cancellationToken);

            if (codeExists)
                throw new ConflictException("An asset with this code already exists.");

            // Serial numbers are optional — not every asset has one — so this is only checked when the user actually supplied one.
            if (!string.IsNullOrWhiteSpace(request.SerialNumber))
            {
                var serialExists = await _unitOfWork.Assets.AnyAsync(a => a.SerialNumber == request.SerialNumber, cancellationToken);

                if (serialExists)
                    throw new ConflictException("An asset with this serial number already exists.");
            }
            request.DepartmentId = request.DepartmentId is null or 0 ? null : request.DepartmentId;
            request.AssignedEmployeeId = request.AssignedEmployeeId is null or 0 ? null : request.AssignedEmployeeId;
            request.LocationId = request.LocationId is null or 0 ? null : request.LocationId;

            // Create used to skip these checks, so a new asset could be "Available" with an employee,
            // or point at an inactive department. Now it applies exactly the same rules as Update.
            request.DepartmentId = await CheckAssignmentAsync(request.Status, request.DepartmentId, request.LocationId,
                                                              request.AssignedEmployeeId, cancellationToken);

            var entity = _mapper.Map<AssetEntity>(request);

            // Identity comes from the validated token, never from the request body.
            entity.CreatedAt = DateTime.UtcNow;
            entity.CreatedByUserId = _currentUser.UserId;

            _unitOfWork.Assets.Add(entity);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            await InvalidateLookupCountsAsync(cancellationToken);
            return new ApiResponse<CreateAssetResponseDto>
            {
                data = _mapper.Map<CreateAssetResponseDto>(entity),
                Success = true,
                Message = "Asset created successfully."
            };
        }

        public async Task<ApiResponse<UpdateAssetResponseDto>> Handle(UpdateAssetCommandModel request, CancellationToken cancellationToken)
        {
            // Parsed before anything else: a malformed value is the client's  mistake, and Convert.FromBase64String would otherwise surface it as a 500.
            if (!TryParseRowVersion(request.RowVersion, out var rowVersion))
                throw new ConflictException("The row version is missing or malformed. Please reload the asset.");

            if (request.Status == (int)AssetStatus.Retired)
                throw new BusinessException("Use the Retire action to retire an asset.");

            if (!EditableStatuses.Contains(request.Status))
                throw new BusinessException("The selected status is not valid.");

            var entity = await _unitOfWork.Assets.GetForUpdateAsync(request.AssetId, cancellationToken);
            if (entity is null)
                throw new NotFoundException("Asset {0} was not found.", request.AssetId);


            // Concurrency FIRST: a stale client is the real error, so it must not be masked
            // by a business rule below — and it saves the uniqueness round-trips.
            if (entity.RowVersion is null || !entity.RowVersion.SequenceEqual(rowVersion))
                throw new ConflictException("This asset was modified by another user. Reload it and try again.");

            // A retired asset is history: nothing on it may change.
            if (entity.Status == (int)AssetStatus.Retired)
                throw new BusinessException("{0} is retired and cannot be edited.", entity.AssetCode);

            request.DepartmentId = request.DepartmentId is null or 0 ? null : request.DepartmentId;
            request.AssignedEmployeeId = request.AssignedEmployeeId is null or 0 ? null : request.AssignedEmployeeId;
            request.LocationId = request.LocationId is null or 0 ? null : request.LocationId;

            // Same assignment rules as Create. Returns the department to save (the employee's, when none was sent).
            request.DepartmentId = await CheckAssignmentAsync(request.Status, request.DepartmentId, request.LocationId,
                                                              request.AssignedEmployeeId, cancellationToken);

            // a.Id != request.AssetId matters: without it, saving an asset whose
            // code did not change would be rejected for clashing with itself.
            var codeExists = await _unitOfWork.Assets.AnyAsync(a => a.AssetCode == request.AssetCode && a.Id != request.AssetId, cancellationToken);

            if (codeExists)
                throw new ConflictException("An asset with this code already exists.");

            // If SerialNumber Not Null or Space
            if (!string.IsNullOrWhiteSpace(request.SerialNumber))
            {
                var serialExists = await _unitOfWork.Assets.AnyAsync(a => a.SerialNumber == request.SerialNumber && a.Id != request.AssetId, cancellationToken);
                if (serialExists)
                    throw new ConflictException("An asset with this serial number already exists.");
            }


            _mapper.Map(request, entity);

            entity.UpdatedAt = DateTime.UtcNow;
            entity.UpdatedByUserId = _currentUser.UserId;

            // Tell EF this is the real rowVersion which must use it in optimistic concurrency during Update
            _unitOfWork.Assets.SetOriginalRowVersion(entity, rowVersion);

            try
            {
                await _unitOfWork.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                throw new ConflictException("This asset was modified by another user. Reload it and try again.");
            }
            await InvalidateLookupCountsAsync(cancellationToken);

            return new ApiResponse<UpdateAssetResponseDto>
            {
                data = _mapper.Map<UpdateAssetResponseDto>(entity),
                Success = true,
                Message = "Asset updated successfully."
            };
        }

        public async Task<ApiResponse<RetireAssetResponseDto>> Handle(RetireAssetCommandModel request, CancellationToken cancellationToken)
        {
            var asset = await _unitOfWork.Assets.GetForUpdateAsync(request.AssetId, cancellationToken);

            if (asset is null)
                throw new NotFoundException("Asset {0} was not found.", request.AssetId);

            if (asset.Status == (int)AssetStatus.Retired)
                throw new BusinessException("Asset is already retired.");

            asset.Status = (int)AssetStatus.Retired;
            asset.RetiredAt = DateTime.UtcNow;
            asset.RetirementReason = request.Reason;
            asset.RetiredByUserId = _currentUser.UserId;

            // to now which use did the retire for assets 
            asset.UpdatedAt = DateTime.UtcNow;
            asset.UpdatedByUserId = _currentUser.UserId;

            _unitOfWork.Assets.SetOriginalRowVersion(asset, Convert.FromBase64String(request.RowVersion));
            try
            {
                await _unitOfWork.SaveChangesAsync(cancellationToken);
                await InvalidateLookupCountsAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                throw new ConcurrencyException("This asset was modified by another user. Reload it and try again.");
            }
            return new ApiResponse<RetireAssetResponseDto>
            {
                Success = true,
                Message = "Asset Retired Successfully",
                data = new RetireAssetResponseDto
                {
                    AssetId = asset.Id,
                    AssetCode = asset.AssetCode,
                    Status = asset.Status,
                    RetiredAt = asset.RetiredAt!.Value,
                    RowVersion = Convert.ToBase64String(asset.RowVersion)
                }
            };
        }
        #endregion

        #region Private
        // The assignment rules shared by Create and Update, written once so the two can never drift apart.
        // Why parameters and not the request: Create and Update are two different classes with the same fields.
        // Returns the department to save: when only an employee is chosen, the asset takes that employee's department.
        private async Task<int?> CheckAssignmentAsync(int status, int? departmentId, int? locationId, int? employeeId, CancellationToken ct)
        {
            // Targets must exist and be active.
            if (departmentId.HasValue && !await _unitOfWork.Departments.ExistsActiveAsync(departmentId.Value, ct))
                throw new BusinessException("The selected department does not exist or is inactive.");

            if (locationId.HasValue && !await _unitOfWork.Locations.ExistsActiveAsync(locationId.Value, ct))
                throw new BusinessException("The selected location does not exist or is inactive.");

            if (employeeId.HasValue)
            {
                var employee = await _unitOfWork.Employees.GetByIdAsync(employeeId.Value, ct)
                               ?? throw new BusinessException("The selected employee does not exist.");

                if (!employee.IsActive)
                    throw new BusinessException("{0} is not an active employee.", employee.FullName);

                // If no department was sent, inherit the employee's own.
                departmentId ??= employee.DepartmentId;

                if (employee.DepartmentId != departmentId)
                    throw new BusinessException("The selected employee does not belong to the selected department.");
            }

            // Status and assignment must agree — otherwise the register holds contradictory data.
            if (status == (int)AssetStatus.Assigned && employeeId is null)
                throw new BusinessException("An assigned asset must have an employee.");

            if (status == (int)AssetStatus.Available && employeeId is not null)
                throw new BusinessException("An available asset cannot have an employee assigned.");

            return departmentId;
        }

        private async Task InvalidateLookupCountsAsync(CancellationToken ct)
        {
            // Lookup lists show AssetsCount per category / location / department / type.
            await _cache.RemoveAsync(CacheKeys.ListsAffectedByAssetChanges);

            foreach(var version in CacheKeys.VersionsAffectedByAssetChanges)
                await _cache.BumpVersionAsync(version);

            // Every cached asset detail (and later the asset list) is now possibly wrong.
            await _cache.BumpVersionAsync(CacheKeys.AssetsVersion);
        }

        // Check If RowVersion Which Client sent it valid or not, and if valid convert it from Base64 into byte[]
        private static bool TryParseRowVersion(string value, out byte[] result)
        {
            result = Array.Empty<byte>();

            if (string.IsNullOrWhiteSpace(value))
                return false;

            try
            {
                result = Convert.FromBase64String(value);
                return result.Length > 0;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        private static readonly int[] EditableStatuses =
        {
            (int)AssetStatus.Available,
            (int)AssetStatus.Assigned,
            (int)AssetStatus.UnderMaintenance,
        };
        #endregion
    }
}