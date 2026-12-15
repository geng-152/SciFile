namespace SciFile.Core.Domain;

/// <summary>菜单语义标识与选择状态的适用性；与显示文案无关。</summary>
public static class SelectionMenuPolicy
{
    public static bool IsVisible(string tag, SelectionContext context, bool hasManualCover = false)
    {
        if (context.Mode == SelectionContextKind.TrashView)
            return context.Count > 0 && tag is "Restore" or "DeletePermanent";
        if (context.Count == 0) return tag is "ViewRefresh" or "ViewEntity" or "ViewSelect" or "ViewGrid" or "ViewTable" or "ViewColumns";
        bool single = context.IsSingle, file = single && context.FileCount == 1;
        return tag switch
        {
            "EditEntity" => single && context.EntityCount == 1,
            "Open" or "ExternalAppsMenu" or "Locate" or "CopyPath" or "Relocate" => file,
            "Summary" or "Cover" or "Related" => single,
            "RemoveCover" => single && file && hasManualCover,
            "AddRelation" => context.Count is 1 or 2,
            "BatchEdit" => context.IsMultiple,
            "CopyPaths" => context.IsMultiple && context.FileCount > 0,
            "Changed" => context.ChangedCount > 0,
            "Favorite" or "Archive" or "Unarchive" or "Trash" => true,
            _ => false
        };
    }
}
