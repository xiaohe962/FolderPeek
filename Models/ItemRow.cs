namespace FolderPeek.Models
{
    /// <summary>
    /// 瀑布流 3 列虚拟化行视图模型（固定 3 槽位，避免 Recycling 回收重建视觉树）
    /// </summary>
    public class ItemRow
    {
        public PeekItemModel? Item0 { get; init; }
        public PeekItemModel? Item1 { get; init; }
        public PeekItemModel? Item2 { get; init; }
    }
}
