using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ProcessYard.App.Actions;
using ProcessYard.App.Actions.Enums;
using ProcessYard.App.Actions.Models;

namespace ProcessYard.App.Workspace;

internal static class TrayLifecycleMenu
{
    private const int IconSizePixels = 16;
    private const int IconDpi = 96;

    public static Action Add(
        NativeMenu menu,
        Func<IReadOnlyList<LifecycleAction>> describe,
        Func<CatalogActionId, Task> execute,
        NativeMenuItemSeparator? separator = null,
        Func<LifecycleAppearance, Bitmap>? iconFor = null)
    {
        var items = new Dictionary<CatalogActionId, NativeMenuItem>();
        foreach (var action in describe())
        {
            var id = action.Id;
            var item = new NativeMenuItem(action.CountLabel) { Icon = iconFor?.Invoke(action.Appearance) };
            item.Click += async (_, _) => await execute(id);
            items.Add(id, item);
            menu.Items.Add(item);
        }

        if (separator is not null)
        {
            menu.Items.Add(separator);
        }

        Refresh();
        return Refresh;

        void Refresh()
        {
            var hasVisibleAction = false;
            foreach (var action in describe())
            {
                var item = items[action.Id];
                item.Header = action.CountLabel;
                item.IsVisible = action.Count > 0;
                hasVisibleAction |= item.IsVisible;
            }

            if (separator is not null)
            {
                separator.IsVisible = hasVisibleAction;
            }
        }
    }

    public static Bitmap CreateIcon(LifecycleAppearance appearance)
    {
        if (!Enum.IsDefined(appearance))
        {
            throw new ArgumentOutOfRangeException(nameof(appearance));
        }

        var (color, path) = appearance switch
        {
            LifecycleAppearance.Start => ("#168052", "M4,2 L14,8 L4,14 Z"),
            LifecycleAppearance.Restart => ("#B95800", "M12,4 L12,1 L16,5 L12,9 L12,6 A5,5 0 1 0 13,10 L15,11 A7,7 0 1 1 12,4 Z"),
            LifecycleAppearance.Stop => ("#B93450", "M3,3 L13,3 L13,13 L3,13 Z")
        };
        var bitmap = new RenderTargetBitmap(new PixelSize(IconSizePixels, IconSizePixels), new Vector(IconDpi, IconDpi));
        using var drawing = bitmap.CreateDrawingContext();
        drawing.DrawGeometry(new SolidColorBrush(Color.Parse(color)), null, StreamGeometry.Parse(path));
        return bitmap;
    }
}