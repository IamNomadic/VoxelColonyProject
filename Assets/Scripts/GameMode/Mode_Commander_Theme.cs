using UnityEngine;

public partial class Mode_Commander
{
    private static GUIStyle[] priorityStyles;
    private static GUIStyle[] workGridPriorityStyles;
    private static readonly Color32[] priorityColors =
    {
        new Color32(83, 87, 97, 255),
        new Color32(161, 52, 48, 255),
        new Color32(161, 98, 36, 255),
        new Color32(65, 117, 69, 255),
        new Color32(48, 88, 132, 255)
    };

    private static GUISkin CommanderSkin
    {
        get
        {
            GUISkin skin = PixelUITheme.Skin;
            if (priorityStyles != null) return skin;
            priorityStyles = new GUIStyle[priorityColors.Length];
            workGridPriorityStyles = new GUIStyle[priorityColors.Length];
            for (int i = 0; i < priorityStyles.Length; i++)
            {
                var style = new GUIStyle(skin.button);
                Color32 color = priorityColors[i];
                PixelUITheme.SetFrame(style,
                    PixelUITheme.PixelFrame(color, new Color32(19, 20, 24, 255), Color.Lerp(color, Color.white, 0.28f)),
                    PixelUITheme.PixelFrame(Color.Lerp(color, Color.white, 0.18f), new Color32(19, 20, 24, 255),
                        Color.Lerp(color, Color.white, 0.45f)),
                    PixelUITheme.PixelFrame(Color.Lerp(color, Color.black, 0.2f), new Color32(19, 20, 24, 255),
                        Color.Lerp(color, Color.white, 0.2f)));
                priorityStyles[i] = style;
                workGridPriorityStyles[i] = new GUIStyle(style) { fontSize = 18, fontStyle = FontStyle.Bold };
            }
            return skin;
        }
    }

    private static GUIStyle PriorityStyle(int priority)
    {
        if (priorityStyles == null) _ = CommanderSkin;
        return priorityStyles[priority];
    }

    private static GUIStyle WorkGridPriorityStyle(int priority)
    {
        if (workGridPriorityStyles == null) _ = CommanderSkin;
        return workGridPriorityStyles[priority];
    }
}

internal static class PixelUITheme
{
    private static GUISkin skin;

    internal static GUISkin Skin
    {
        get
        {
            if (skin != null) return skin;
            skin = Object.Instantiate(GUI.skin);
            skin.hideFlags = HideFlags.HideAndDontSave;
            Font font = Resources.Load<Font>("CommanderUI/PixelifySans");
            if (font != null) skin.font = font;
            else Debug.LogWarning("Pixel UI font is missing; using the default UI font.");

            var lightText = new Color32(244, 237, 211, 255);
            SetTextColors(skin.label, lightText);
            SetTextColors(skin.box, lightText);
            SetTextColors(skin.button, lightText);
            SetTextColors(skin.toggle, lightText);
            SetTextColors(skin.textField, lightText);
            skin.label.fontSize = 12;
            skin.box.fontSize = 12;
            skin.button.fontSize = 12;
            skin.toggle.fontSize = 12;
            skin.textField.fontSize = 12;
            var panel = PixelFrame(new Color32(24, 29, 37, 245), new Color32(7, 11, 17, 255),
                new Color32(101, 114, 118, 255));
            var button = PixelFrame(new Color32(69, 78, 82, 255), new Color32(15, 20, 25, 255),
                new Color32(133, 149, 143, 255));
            var hover = PixelFrame(new Color32(91, 105, 99, 255), new Color32(15, 20, 25, 255),
                new Color32(194, 193, 144, 255));
            var pressed = PixelFrame(new Color32(47, 59, 61, 255), new Color32(12, 16, 20, 255),
                new Color32(105, 126, 111, 255));
            skin.box.normal.background = panel;
            skin.box.border = new RectOffset(3, 3, 3, 3);
            SetFrame(skin.button, button, hover, pressed);
            skin.textField.normal.background = pressed;
            skin.textField.focused.background = hover;
            skin.textField.border = new RectOffset(3, 3, 3, 3);
            skin.settings.cursorColor = lightText;
            skin.settings.selectionColor = new Color(0.35f, 0.52f, 0.55f, 0.75f);
            return skin;
        }
    }

    private static void SetTextColors(GUIStyle style, Color normal)
    {
        style.normal.textColor = normal;
        style.hover.textColor = normal;
        style.active.textColor = normal;
        style.focused.textColor = normal;
        style.onNormal.textColor = normal;
        style.onHover.textColor = normal;
        style.onActive.textColor = normal;
        style.onFocused.textColor = normal;
    }

    internal static void SetFrame(GUIStyle style, Texture2D normal, Texture2D hover, Texture2D active)
    {
        style.border = new RectOffset(3, 3, 3, 3);
        style.normal.background = normal;
        style.focused.background = normal;
        style.hover.background = hover;
        style.active.background = active;
        style.onNormal.background = active;
        style.onFocused.background = active;
        style.onHover.background = hover;
        style.onActive.background = active;
    }

    internal static Texture2D PixelFrame(Color32 fill, Color32 border, Color32 highlight)
    {
        var texture = new Texture2D(8, 8, TextureFormat.RGBA32, false)
        {
            name = "Commander pixel frame",
            hideFlags = HideFlags.HideAndDontSave,
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp
        };
        var pixels = new Color32[64];
        for (int y = 0; y < 8; y++)
        for (int x = 0; x < 8; x++)
            pixels[y * 8 + x] = x == 0 || y == 0 || x == 7 || y == 7 ? border
                : x == 1 || y == 6 ? highlight : fill;
        texture.SetPixels32(pixels);
        texture.Apply(false, true);
        return texture;
    }
}
