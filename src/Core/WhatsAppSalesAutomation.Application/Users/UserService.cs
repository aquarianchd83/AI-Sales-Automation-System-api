using FluentValidation;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using WhatsAppSalesAutomation.Application.Billing;
using WhatsAppSalesAutomation.Application.Audit;
using WhatsAppSalesAutomation.Application.Common.Exceptions;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Common.Models;
using WhatsAppSalesAutomation.Domain.Constants;
using WhatsAppSalesAutomation.Domain.Entities.Identity;

namespace WhatsAppSalesAutomation.Application.Users;

public class UserService : IUserService
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly RoleManager<ApplicationRole> _roleManager;
    private readonly ITenantContext _tenantContext;
    private readonly IPlanLimitsService _planLimits;
    private readonly IValidator<CreateUserRequest> _createValidator;
    private readonly IValidator<UpdateUserRequest> _updateValidator;
    private readonly IValidator<AssignRolesRequest> _assignRolesValidator;
    private readonly IAuditTrailWriter _audit;
    private readonly IApplicationDbContext _context;

    public UserService(
        UserManager<ApplicationUser> userManager,
        RoleManager<ApplicationRole> roleManager,
        ITenantContext tenantContext,
        IPlanLimitsService planLimits,
        IValidator<CreateUserRequest> createValidator,
        IValidator<UpdateUserRequest> updateValidator,
        IValidator<AssignRolesRequest> assignRolesValidator,
        IAuditTrailWriter audit,
        IApplicationDbContext context)
    {
        _audit = audit;
        _context = context;
        _userManager = userManager;
        _roleManager = roleManager;
        _tenantContext = tenantContext;
        _planLimits = planLimits;
        _createValidator = createValidator;
        _updateValidator = updateValidator;
        _assignRolesValidator = assignRolesValidator;
    }

    public async Task<PagedResult<UserDto>> GetPagedAsync(PagedRequest request, CancellationToken cancellationToken = default)
    {
        var query = _userManager.Users.AsQueryable();

        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var search = request.Search.Trim();
            query = query.Where(u => u.FullName.Contains(search) || (u.Email != null && u.Email.Contains(search)));
        }

        var users = await query
            .ApplySort(request, q => q.OrderBy(u => u.FullName), u => u.Id,
                ("fullName", u => u.FullName),
                ("email", u => u.Email),
                ("isActive", u => u.IsActive),
                ("lastLoginAt", u => u.LastLoginAt))
            .Skip((request.Page - 1) * request.PageSize)
            .Take(request.PageSize)
            .ToListAsync(cancellationToken);
        var totalCount = await query.CountForPageAsync(request.Page, request.PageSize, users.Count, cancellationToken);

        // Roles for the whole page in one query, not a GetRolesAsync round trip per user.
        var rolesByUser = await _context.RolesByUserAsync(users.Select(u => u.Id), cancellationToken);
        var dtos = users.Select(user => user.ToDto(rolesByUser.For(user.Id))).ToList();

        return new PagedResult<UserDto>(dtos, totalCount, request.Page, request.PageSize);
    }

    public async Task<UserDto> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var user = await _userManager.FindByIdAsync(id.ToString())
            ?? throw new NotFoundException(nameof(ApplicationUser), id);

        var roles = await _userManager.GetRolesAsync(user);
        return user.ToDto(roles);
    }

    public async Task<UserDto> CreateAsync(CreateUserRequest request, CancellationToken cancellationToken = default)
    {
        await _createValidator.ValidateAndThrowAsync(request, cancellationToken);

        var tenantId = _tenantContext.TenantId
            ?? throw new InvalidOperationException("Cannot create a user without a tenant in scope.");
        await _planLimits.EnsureCanAddUserAsync(tenantId, cancellationToken);

        var existing = await _userManager.FindByEmailAsync(request.Email);
        if (existing is not null)
            throw new ConflictException($"A user with email '{request.Email}' already exists.");

        var user = new ApplicationUser
        {
            // Bug fix: this was never set before, silently leaving every user a tenant Admin created
            // with no TenantId at all - invisible to that tenant's own user list (ApplicationUser's
            // query filter compares TenantId to the ambient tenant) and unable to see any tenant-owned
            // data after logging in (every other filter compares TenantId to a JWT claim this user's
            // token would never carry). See ApplicationDbContext.ApplyTenantQueryFilters for both
            // filters this was silently defeating.
            TenantId = tenantId,
            UserName = request.Email,
            Email = request.Email,
            FullName = request.FullName,
            PhoneNumber = request.PhoneNumber,
            IsActive = true,
            EmailConfirmed = true
        };

        var result = await _userManager.CreateAsync(user, request.Password);
        if (!result.Succeeded)
            throw new ValidationException(result.Errors.Select(e => new FluentValidation.Results.ValidationFailure(nameof(request.Password), e.Description)));

        await _userManager.AddToRolesAsync(user, request.Roles);

        var roles = await _userManager.GetRolesAsync(user);
        await RecordRolesAsync(user, Array.Empty<string>(), roles, cancellationToken);
        return user.ToDto(roles);
    }

    public async Task<UserDto> UpdateAsync(Guid id, UpdateUserRequest request, CancellationToken cancellationToken = default)
    {
        await _updateValidator.ValidateAndThrowAsync(request, cancellationToken);

        var user = await _userManager.FindByIdAsync(id.ToString())
            ?? throw new NotFoundException(nameof(ApplicationUser), id);

        user.FullName = request.FullName;
        if (!WhatsAppSalesAutomation.Application.Auth.PhoneNumbers.Same(user.PhoneNumber, request.PhoneNumber))
            user.PhoneNumberConfirmed = false;
        user.PhoneNumber = request.PhoneNumber;
        user.IsActive = request.IsActive;

        await _userManager.UpdateAsync(user);

        var roles = await _userManager.GetRolesAsync(user);
        return user.ToDto(roles);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var user = await _userManager.FindByIdAsync(id.ToString())
            ?? throw new NotFoundException(nameof(ApplicationUser), id);

        user.IsActive = false;
        await _userManager.UpdateAsync(user);
    }

    public async Task<UserDto> AssignRolesAsync(Guid id, AssignRolesRequest request, CancellationToken cancellationToken = default)
    {
        await _assignRolesValidator.ValidateAndThrowAsync(request, cancellationToken);

        var user = await _userManager.FindByIdAsync(id.ToString())
            ?? throw new NotFoundException(nameof(ApplicationUser), id);

        var currentRoles = await _userManager.GetRolesAsync(user);
        var toRemove = currentRoles.Except(request.Roles, StringComparer.OrdinalIgnoreCase).ToList();
        var toAdd = request.Roles.Except(currentRoles, StringComparer.OrdinalIgnoreCase).ToList();

        if (toRemove.Count > 0)
            await _userManager.RemoveFromRolesAsync(user, toRemove);
        if (toAdd.Count > 0)
            await _userManager.AddToRolesAsync(user, toAdd);

        var roles = await _userManager.GetRolesAsync(user);
        if (toRemove.Count > 0 || toAdd.Count > 0)
            await RecordRolesAsync(user, currentRoles, roles, cancellationToken);
        return user.ToDto(roles);
    }

    /// <summary>Roles live in a join table, not on the user, so the save interceptor cannot see them change. Who gets to do what is
    /// exactly what an admin will want to look back on.</summary>
    private async Task RecordRolesAsync(ApplicationUser user, IEnumerable<string> before, IEnumerable<string> after, CancellationToken cancellationToken)
    {
        if (user.TenantId is not { } tenantId)
            return;

        await _audit.RecordAsync(
            tenantId, "User", user.Id, Domain.Entities.Audit.AuditAction.Update,
            new Dictionary<string, object?>
            {
                ["Roles"] = new Dictionary<string, object?>
                {
                    ["from"] = before.OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToList(),
                    ["to"] = after.OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToList()
                }
            },
            cancellationToken);
    }

    /// <summary>Only the roles a tenant Admin can assign (<see cref="AppRoles.All"/>) - the same set
    /// CreateUserRequest/AssignRolesRequest validation accepts. The AspNetRoles table also holds
    /// PlatformSuperAdmin (and possibly the retired SuperAdmin on older databases), neither of which
    /// may be offered on a tenant's own Users screen.</summary>
    public async Task<IReadOnlyList<string>> GetAllRolesAsync(CancellationToken cancellationToken = default)
    {
        var tenantRoles = AppRoles.All.ToArray();
        return await _roleManager.Roles
            .Where(r => r.Name != null && tenantRoles.Contains(r.Name))
            .Select(r => r.Name!)
            .ToListAsync(cancellationToken);
    }
}
