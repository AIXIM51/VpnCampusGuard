namespace VpnCampusGuard.ViewModels;

/// <summary>六张桌宠动作贴图的无相邻重复轮换池。</summary>
public sealed class MascotStickerPool
{
    private static readonly string[] StickerNames = ["escalated", "conflict", "handling", "standby", "campus", "idle"];
    private readonly Random _random;
    private int[] _order = [];
    private int _position;
    private int _last = -1;

    public static IReadOnlyList<Uri> Stickers { get; } = CreateStickers();

    private static IReadOnlyList<Uri> CreateStickers()
    {
        _ = System.IO.Packaging.PackUriHelper.UriSchemePack;
        return Array.AsReadOnly(StickerNames
            .Select(name => new Uri($"pack://application:,,,/Assets/Stickers/guard_{name}.gif"))
            .ToArray());
    }

    public MascotStickerPool() : this(Random.Shared) { }

    internal MascotStickerPool(Random random) => _random = random;

    public Uri Current => _last < 0 ? Stickers[NextIndex()] : Stickers[_last];

    public Uri Next() => Stickers[NextIndex()];

    private int NextIndex()
    {
        if (_position >= _order.Length)
        {
            _order = Enumerable.Range(0, Stickers.Count).OrderBy(_ => _random.Next()).ToArray();
            if (_last >= 0 && _order[0] == _last)
            {
                int swap = Array.FindIndex(_order, 1, x => x != _last);
                (_order[0], _order[swap]) = (_order[swap], _order[0]);
            }
            _position = 0;
        }

        _last = _order[_position++];
        return _last;
    }
}
