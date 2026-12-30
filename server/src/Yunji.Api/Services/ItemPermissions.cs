using Yunji.Core.Entities;
using Yunji.Data;
using Microsoft.EntityFrameworkCore;

namespace Yunji.Api.Services;

public static class ItemPermissions
{
    public const string Edit = "edit";
    public const string Delete = "delete";
    public const string Add = "add";

    /// <summary>
    /// 服务端强制读取权限：创建者/管理员始终可读；私有条目仅创建者可读；
    /// 组织条目默认所有成员可读，命中 ACL 规则时以规则为准（user 优先于 everyone）。
    /// </summary>
    public static bool CanRead(Item item, string accountId, string role, IEnumerable<ItemAclRule> rules)
    {
        if (OrgRoles.CanManage(role) || item.CreatedBy == accountId) return true;
        if (item.Scope == "private") return false;
        var list = rules as IReadOnlyList<ItemAclRule> ?? rules.ToList();
        var rule = list.FirstOrDefault(r => r.PrincipalType == PrincipalTypes.User && r.PrincipalId == accountId)
                   ?? list.FirstOrDefault(r => r.PrincipalType == PrincipalTypes.Everyone);
        return rule?.CanRead ?? true;
    }

    public static async Task<bool> CanReadAsync(YunjiDbContext db, string orgId, string itemId, string accountId, string role)
    {
        var item = await db.Items.FirstOrDefaultAsync(i => i.OrgId == orgId && i.ItemId == itemId);
        if (item is null) return false;
        var rules = await db.ItemAcls.Where(r => r.OrgId == orgId && r.ItemId == itemId).ToListAsync();
        return CanRead(item, accountId, role, rules);
    }

    /// <summary>
    /// 判定成员对条目的动作权限。规则：
    /// 创建者与组织管理员始终放行；私有条目默认仅创建者；
    /// 有 ACL 时以命中规则为准（user 优先于 everyone）；无 ACL 时成员可编辑/加项、不可删除。
    /// </summary>
    public static async Task<bool> CanAsync(
        YunjiDbContext db, string orgId, string itemId, string accountId, string role, string action)
    {
        if (OrgRoles.CanManage(role)) return true;

        var item = await db.Items.FirstOrDefaultAsync(i => i.OrgId == orgId && i.ItemId == itemId);
        if (item is null) return false;
        if (item.CreatedBy == accountId) return true;

        // 密码锁定条目：服务端无法验证密码，因此默认只允许创建者/管理员写入，
        // 避免没有密码的成员覆盖或删除密文（即使 ACL 授予了编辑权）。
        if (IsPasswordLocked(item)) return false;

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

    /// <summary>wrapped_key v2：0x02 || salt(16) || AEAD(60)，共 77 字节。</summary>
    public static bool IsPasswordLocked(Item item)
        => item.WrappedKey.Length == 77 && item.WrappedKey[0] == 0x02;

    public static bool CanCreate(Organization org, string role)
        => org.CreatePolicy != "admins" || OrgRoles.CanManage(role);

    public static bool CanManageAcl(string itemCreator, string accountId, string role)
        => itemCreator == accountId || OrgRoles.CanManage(role);
}
