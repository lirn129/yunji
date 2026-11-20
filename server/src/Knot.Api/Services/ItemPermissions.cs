using Knot.Core.Entities;
using Knot.Data;
using Microsoft.EntityFrameworkCore;

namespace Knot.Api.Services;

public static class ItemPermissions
{
    public const string Edit = "edit";
    public const string Delete = "delete";
    public const string Add = "add";

    /// <summary>
    /// 判定成员对条目的动作权限。规则：
    /// 创建者与组织管理员始终放行；私有条目默认仅创建者；
    /// 有 ACL 时以命中规则为准（user 优先于 everyone）；无 ACL 时成员可编辑/加项、不可删除。
    /// </summary>
    public static async Task<bool> CanAsync(
        KnotDbContext db, string orgId, string itemId, string accountId, string role, string action)
    {
        if (OrgRoles.CanManage(role)) return true;

        var item = await db.Items.FirstOrDefaultAsync(i => i.OrgId == orgId && i.ItemId == itemId);
        if (item is null) return false;
        if (item.CreatedBy == accountId) return true;

        var rules = await db.ItemAcls
            .Where(r => r.OrgId == orgId && r.ItemId == itemId)
            .ToListAsync();

        if (rules.Count == 0)
        {
            if (item.Scope == "private") return false;
            return action is Edit or Add;
        }

        var rule =
            rules.FirstOrDefault(r => r.PrincipalType == PrincipalTypes.User && r.PrincipalId == accountId)
            ?? rules.FirstOrDefault(r => r.PrincipalType == PrincipalTypes.Everyone);

        if (rule is null) return false;
        return action switch
        {
            Edit => rule.CanEdit,
            Delete => rule.CanDelete,
            Add => rule.CanAdd,
            _ => false,
        };
    }

    public static bool CanCreate(Organization org, string role)
        => org.CreatePolicy != "admins" || OrgRoles.CanManage(role);

    public static bool CanManageAcl(string itemCreator, string accountId, string role)
        => itemCreator == accountId || OrgRoles.CanManage(role);
}
