using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PopBar.UI;

/// <summary>
/// The icons everything in PopBar draws, by value: a built-in name (Lucide stroke icons, 24x24 viewbox, plus filled
/// brand logos), a name a plugin registered (<see cref="Register"/>), inline SVG markup, or raw SVG path data (filled).
/// All are drawn in one colour, so they follow the theme.
/// </summary>
public static class Icons
{
    private static readonly Dictionary<string, string> Data = new(StringComparer.OrdinalIgnoreCase)
    {
        ["copy"] = "M10 8h10a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H10a2 2 0 0 1-2-2V10a2 2 0 0 1 2-2z M4 16c-1.1 0-2-.9-2-2V4c0-1.1.9-2 2-2h10c1.1 0 2 .9 2 2",
        ["search"] = "M19 11a8 8 0 1 1 -16 0a8 8 0 1 1 16 0 M21 21l-4.3-4.3",
        ["languages"] = "M5 8l6 6 M4 14l6-6 2-3 M2 5h12 M7 2h1 M22 22l-5-10-5 10 M14 18h6",
        ["external-link"] = "M15 3h6v6 M10 14L21 3 M18 13v6a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h6",
        ["link"] = "M10 13a5 5 0 0 0 7.54.54l3-3a5 5 0 0 0-7.07-7.07l-1.72 1.71 M14 11a5 5 0 0 0-7.54-.54l-3 3a5 5 0 0 0 7.07 7.07l1.71-1.71",
        ["send"] = "M14.536 21.686a.5.5 0 0 0 .937-.024l6.5-19a.496.496 0 0 0-.635-.635l-19 6.5a.5.5 0 0 0-.024.937l7.93 3.18a2 2 0 0 1 1.112 1.11z M21.854 2.147l-10.94 10.939",
        ["mail"] = "M4 4h16a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2z M22 7l-8.97 5.7a1.94 1.94 0 0 1-2.06 0L2 7",
        ["case-upper"] = "M3 15l4-8 4 8 M4 13h6 M15 11h4.5a2 2 0 0 1 0 4h-4.5V7h4a2 2 0 0 1 0 4",
        ["case-lower"] = "M10 12a3 3 0 1 1 -6 0a3 3 0 1 1 6 0 M10 9v6 M20 12a3 3 0 1 1 -6 0a3 3 0 1 1 6 0 M14 7v8",
        ["clipboard"] = "M9 2h6a1 1 0 0 1 1 1v2a1 1 0 0 1-1 1H9a1 1 0 0 1-1-1V3a1 1 0 0 1 1-1z M16 4h2a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2h2",
        ["clipboard-paste"] = "M15 2H9a1 1 0 0 0-1 1v2c0 .6.4 1 1 1h6c.6 0 1-.4 1-1V3c0-.6-.4-1-1-1Z M8 4H6a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h4 M16 4h2a2 2 0 0 1 2 2v2 M11 14h10 M17 10l4 4-4 4",
        ["terminal"] = "M4 17l6-6-6-6 M12 19h8",
        ["globe"] = "M22 12a10 10 0 1 1 -20 0a10 10 0 1 1 20 0 M12 2a14.5 14.5 0 0 0 0 20 M12 2a14.5 14.5 0 0 1 0 20 M2 12h20",
        ["scissors"] = "M9 6a3 3 0 1 1 -6 0a3 3 0 1 1 6 0 M8.12 8.12L12 12 M20 4L8.12 15.88 M9 18a3 3 0 1 1 -6 0a3 3 0 1 1 6 0 M14.8 14.8L20 20",
        ["sparkles"] = "M9.937 15.5A2 2 0 0 0 8.5 14.063l-6.135-1.582a.5.5 0 0 1 0-.962L8.5 9.936A2 2 0 0 0 9.937 8.5l1.582-6.135a.5.5 0 0 1 .963 0L14.063 8.5A2 2 0 0 0 15.5 9.937l6.135 1.581a.5.5 0 0 1 0 .964L15.5 14.063a2 2 0 0 0-1.437 1.437l-1.582 6.135a.5.5 0 0 1-.963 0z M20 3v4 M22 5h-4 M4 17v2 M5 18H3",
        ["hash"] = "M4 9h16 M4 15h16 M10 3L8 21 M16 3l-2 18",
        ["type"] = "M4 7V4h16v3 M9 20h6 M12 4v16",
        ["bookmark"] = "M19 21l-7-4-7 4V5a2 2 0 0 1 2-2h10a2 2 0 0 1 2 2v16z",
        ["message-square"] = "M21 15a2 2 0 0 1-2 2H7l-4 4V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2z",
        ["bot"] = "M12 8V4H8 M4 8h16a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2v-8a2 2 0 0 1 2-2z M2 14h2 M20 14h2 M15 13v2 M9 13v2",
        ["calculator"] = "M4 2h16a2 2 0 0 1 2 2v16a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2z M8 6h8 M16 14v4 M16 10h.01 M12 10h.01 M8 10h.01 M12 14h.01 M8 14h.01 M12 18h.01 M8 18h.01",
        ["book-open"] = "M12 7v14 M3 18a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1h5a4 4 0 0 1 4 4 4 4 0 0 1 4-4h5a1 1 0 0 1 1 1v13a1 1 0 0 1-1 1h-6a3 3 0 0 0-3 3 3 3 0 0 0-3-3z",
        ["pencil"] = "M21.174 6.812a1 1 0 0 0-3.986-3.987L3.842 16.174a2 2 0 0 0-.5.83l-1.321 4.352a.5.5 0 0 0 .623.622l4.353-1.32a2 2 0 0 0 .83-.497z M15 5l4 4",
        ["trash"] = "M3 6h18 M19 6v14c0 1-1 2-2 2H7c-1 0-2-1-2-2V6 M8 6V4c0-1 1-2 2-2h4c1 0 2 1 2 2v2",
        ["arrow-up"] = "M12 19V5 M5 12l7-7 7 7",
        ["arrow-down"] = "M12 5v14 M19 12l-7 7-7-7",
        ["plus"] = "M5 12h14 M12 5v14",
        ["settings"] = "M15 12a3 3 0 1 1 -6 0a3 3 0 1 1 6 0 M12.22 2h-.44a2 2 0 0 0-2 2v.18a2 2 0 0 1-1 1.73l-.43.25a2 2 0 0 1-2 0l-.15-.08a2 2 0 0 0-2.73.73l-.22.38a2 2 0 0 0 .73 2.73l.15.1a2 2 0 0 1 1 1.72v.51a2 2 0 0 1-1 1.74l-.15.09a2 2 0 0 0-.73 2.73l.22.38a2 2 0 0 0 2.73.73l.15-.08a2 2 0 0 1 2 0l.43.25a2 2 0 0 1 1 1.73V20a2 2 0 0 0 2 2h.44a2 2 0 0 0 2-2v-.18a2 2 0 0 1 1-1.73l.43-.25a2 2 0 0 1 2 0l.15.08a2 2 0 0 0 2.73-.73l.22-.39a2 2 0 0 0-.73-2.73l-.15-.08a2 2 0 0 1-1-1.74v-.5a2 2 0 0 1 1-1.74l.15-.09a2 2 0 0 0 .73-2.73l-.22-.39a2 2 0 0 0-2.73-.73l-.15.08a2 2 0 0 1-2 0l-.43-.25a2 2 0 0 1-1-1.73V4a2 2 0 0 0-2-2z",
        ["circle"] = "M22 12a10 10 0 1 1 -20 0a10 10 0 1 1 20 0",
        ["star"] = "M11.525 2.295a.53.53 0 0 1 .95 0l2.31 4.679a2.123 2.123 0 0 0 1.595 1.16l5.166.756a.53.53 0 0 1 .294.904l-3.736 3.638a2.123 2.123 0 0 0-.611 1.878l.882 5.14a.53.53 0 0 1-.771.56l-4.618-2.428a2.122 2.122 0 0 0-1.973 0L6.396 21.01a.53.53 0 0 1-.77-.56l.881-5.139a2.122 2.122 0 0 0-.611-1.879L2.16 9.795a.53.53 0 0 1 .294-.906l5.165-.755a2.122 2.122 0 0 0 1.597-1.16z",
        ["quote"] = "M16 3a2 2 0 0 0-2 2v6a2 2 0 0 0 2 2 1 1 0 0 1 1 1v1a2 2 0 0 1-2 2 1 1 0 0 0-1 1v2a1 1 0 0 0 1 1 6 6 0 0 0 6-6V5a2 2 0 0 0-2-2z M5 3a2 2 0 0 0-2 2v6a2 2 0 0 0 2 2 1 1 0 0 1 1 1v1a2 2 0 0 1-2 2 1 1 0 0 0-1 1v2a1 1 0 0 0 1 1 6 6 0 0 0 6-6V5a2 2 0 0 0-2-2z",
        ["x"] = "M18 6L6 18 M6 6l12 12",
        ["puzzle"] = "M19.439 7.85c-.049.322.059.648.289.878l1.568 1.568c.47.47.706 1.087.706 1.704s-.235 1.233-.706 1.704l-1.611 1.611a.98.98 0 0 1-.837.276c-.47-.07-.802-.48-.968-.925a2.501 2.501 0 1 0-3.214 3.214c.446.166.855.497.925.968a.979.979 0 0 1-.276.837l-1.61 1.61a2.404 2.404 0 0 1-1.705.707 2.402 2.402 0 0 1-1.704-.706l-1.568-1.568a1.026 1.026 0 0 0-.877-.29c-.493.074-.84.504-1.02.968a2.5 2.5 0 1 1-3.237-3.237c.464-.18.894-.527.967-1.02a1.026 1.026 0 0 0-.289-.877l-1.568-1.568A2.402 2.402 0 0 1 1.998 12c0-.617.236-1.234.706-1.704L4.23 8.77c.24-.24.581-.353.917-.303.515.077.877.528 1.073 1.01a2.5 2.5 0 1 0 3.259-3.259c-.482-.196-.933-.558-1.01-1.073-.05-.336.062-.676.303-.917l1.525-1.525A2.402 2.402 0 0 1 12 1.998c.617 0 1.234.236 1.704.706l1.568 1.568c.23.23.556.338.877.29.493-.074.84-.504 1.02-.968a2.5 2.5 0 1 1 3.237 3.237c-.464.18-.894.527-.967 1.02Z",
        ["info"] = "M22 12a10 10 0 1 1 -20 0a10 10 0 1 1 20 0 M12 16v-4 M12 8h.01",
        ["zap"] = "M4 14a1 1 0 0 1-.78-1.63l9.9-10.2a.5.5 0 0 1 .86.46l-1.92 6.02A1 1 0 0 0 13 10h7a1 1 0 0 1 .78 1.63l-9.9 10.2a.5.5 0 0 1-.86-.46l1.92-6.02A1 1 0 0 0 11 14z",
        ["sliders"] = "M4 21v-7 M4 10V3 M12 21v-9 M12 8V3 M20 21v-5 M20 12V3 M2 14h4 M10 8h4 M18 16h4",
        ["mouse-pointer"] = "M12.586 12.586 19 19 M3.688 3.037a.497.497 0 0 0-.651.651l6.5 15.999a.501.501 0 0 0 .947-.062l1.569-6.083a2 2 0 0 1 1.448-1.479l6.124-1.579a.5.5 0 0 0 .063-.947z",
        ["chevron-down"] = "M6 9l6 6 6-6",
        ["chevron-up"] = "M18 15l-6-6-6 6",
        ["chevrons-down"] = "M7 6l5 5 5-5M7 13l5 5 5-5",
        ["chevrons-up"] = "M17 11l-5-5-5 5M17 18l-5-5-5 5",
        ["chevron-right"] = "M9 18l6-6-6-6",
        ["chevron-left"] = "M15 18l-6-6 6-6",
        ["ellipsis"] = "M13 12a1 1 0 1 1-2 0a1 1 0 1 1 2 0 M20 12a1 1 0 1 1-2 0a1 1 0 1 1 2 0 M6 12a1 1 0 1 1-2 0a1 1 0 1 1 2 0",
        ["power"] = "M12 2v10 M18.4 6.6a9 9 0 1 1-12.77.04",
        ["toggle-right"] = "M2 12a5 5 0 0 1 5-5h10a5 5 0 0 1 0 10H7a5 5 0 0 1-5-5z M17 12a2 2 0 1 1-4 0a2 2 0 0 1 4 0",
        ["toggle-left"] = "M2 12a5 5 0 0 1 5-5h10a5 5 0 0 1 0 10H7a5 5 0 0 1-5-5z M11 12a2 2 0 1 1-4 0a2 2 0 0 1 4 0",
        ["circle-alert"] = "M12 22a10 10 0 1 0 0-20a10 10 0 0 0 0 20z M12 8v4 M12 16h.01",
        ["server"] = "M4 2h16a2 2 0 0 1 2 2v4a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2z M4 14h16a2 2 0 0 1 2 2v4a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2v-4a2 2 0 0 1 2-2z M6 6h.01 M6 18h.01",
        ["pin"] = "M12 17v5 M9 10.76a2 2 0 0 1-1.11 1.79l-1.78.9A2 2 0 0 0 5 15.24V16a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-.76a2 2 0 0 0-1.11-1.79l-1.78-.9A2 2 0 0 1 15 10.76V7a1 1 0 0 1 1-1 2 2 0 0 0 0-4H8a2 2 0 0 0 0 4 1 1 0 0 1 1 1z",
        ["grip-vertical"] = "M10 5a1 1 0 1 1 -2 0a1 1 0 1 1 2 0 M10 12a1 1 0 1 1 -2 0a1 1 0 1 1 2 0 M10 19a1 1 0 1 1 -2 0a1 1 0 1 1 2 0 M16 5a1 1 0 1 1 -2 0a1 1 0 1 1 2 0 M16 12a1 1 0 1 1 -2 0a1 1 0 1 1 2 0 M16 19a1 1 0 1 1 -2 0a1 1 0 1 1 2 0",
        ["qr-code"] = "M4 3h3a1 1 0 0 1 1 1v3a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1z M17 3h3a1 1 0 0 1 1 1v3a1 1 0 0 1-1 1h-3a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1z M4 16h3a1 1 0 0 1 1 1v3a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1v-3a1 1 0 0 1 1-1z M21 16h-3a2 2 0 0 0-2 2v3 M21 21v.01 M12 7v3a2 2 0 0 1-2 2H7 M3 12h.01 M12 3h.01 M12 16v.01 M16 12h1 M21 12v.01 M12 21v-1",
        ["code"] = "M16 18l6-6-6-6 M8 6l-6 6 6 6",
        ["braces"] = "M8 3H7a2 2 0 0 0-2 2v5a2 2 0 0 1-2 2 2 2 0 0 1 2 2v5c0 1.1.9 2 2 2h1 M16 21h1a2 2 0 0 0 2-2v-5c0-1.1.9-2 2-2a2 2 0 0 1-2-2V5a2 2 0 0 0-2-2h-1",
        ["key"] = "M15.5 7.5l2.3 2.3a1 1 0 0 0 1.4 0l2.1-2.1a1 1 0 0 0 0-1.4L19 4 M21 2l-9.6 9.6 M13 15.5a5.5 5.5 0 1 1 -11 0a5.5 5.5 0 1 1 11 0",
        ["clock"] = "M22 12a10 10 0 1 1 -20 0a10 10 0 1 1 20 0 M12 6v6l4 2",
        ["sticky-note"] = "M16 3H5a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2V8z M15 3v4a2 2 0 0 0 2 2h4",
        ["scan-text"] = "M3 7V5a2 2 0 0 1 2-2h2 M17 3h2a2 2 0 0 1 2 2v2 M21 17v2a2 2 0 0 1-2 2h-2 M7 21H5a2 2 0 0 1-2-2v-2 M7 8h8 M7 12h10 M7 16h6",
        ["film"] = "M4 3h16a1 1 0 0 1 1 1v16a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1z M7 3v18 M3 7.5h4 M3 12h18 M3 16.5h4 M17 3v18 M17 7.5h4 M17 16.5h4",
        ["arrow-down-to-line"] = "M12 17V3 M6 11l6 6 6-6 M19 21H5",
        ["scroll-capture"] = "M6 2h12a2 2 0 0 1 2 2v7 M4 11V4a2 2 0 0 1 2-2 M4 15v5a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2v-5 M9 12l3 3 3-3 M12 7v8",
        ["pause"] = "M7 4h3v16H7z M14 4h3v16h-3z",
        ["eye"] = "M2 12s3-7 10-7 10 7 10 7-3 7-10 7-10-7-10-7z M15 12a3 3 0 1 1 -6 0a3 3 0 1 1 6 0",
        // OpenRouter's forked arrows and xAI's slashed X (Grok), as line icons
        ["openrouter"] = "M2 12h4c3 0 4-6 8-6h6 M2 12h4c3 0 4 6 8 6h6 M17 3l3 3l-3 3 M17 15l3 3l-3 3",
        ["grok"] = "M4 20L20 4 M4 4l7.5 10 M15 15l5 5",
        ["image"] ="M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1 -2 2H5a2 2 0 0 1 -2 -2V5a2 2 0 0 1 2 -2z M7 9a2 2 0 1 0 4 0a2 2 0 1 0 -4 0 M21 15l-3.086 -3.086a2 2 0 0 0 -2.828 0L6 21",
        ["volume-2"] = "M11 4.7v14.6L6.4 15.6H3a1 1 0 0 1 -1 -1V9.4a1 1 0 0 1 1 -1h3.4z M16 9a5 5 0 0 1 0 6 M19.4 18.4a9 9 0 0 0 0 -12.8",
        ["eye-off"] = "M10.733 5.076a10.744 10.744 0 0 1 11.205 6.575 1 1 0 0 1 0 .696 10.747 10.747 0 0 1-1.444 2.49 M14.084 14.158a3 3 0 0 1-4.242-4.242 M17.479 17.499a10.75 10.75 0 0 1-15.417-5.151 1 1 0 0 1 0-.696 10.75 10.75 0 0 1 4.446-5.143 M2 2l20 20",
        ["square"] ="M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2z",
        ["move-up-right"] = "M7 17L17 7 M7 7h10v10",
        ["pen"] = "M12 20h9 M16.376 3.622a1 1 0 0 1 3.002 3.002L7.368 18.635a2 2 0 0 1-.855.506l-2.872.838a.5.5 0 0 1-.62-.62l.838-2.872a2 2 0 0 1 .506-.854z",
        ["grid"] = "M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2z M3 9h18 M3 15h18 M9 3v18 M15 3v18",
        ["undo"] = "M9 14L4 9l5-5 M4 9h10.5a5.5 5.5 0 0 1 5.5 5.5a5.5 5.5 0 0 1-5.5 5.5H11",
        ["download"] = "M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4 M7 10l5 5 5-5 M12 15V3",
        ["check"] = "M20 6L9 17l-5-5",
        ["crop"] = "M6 2v14a2 2 0 0 0 2 2h14 M18 22V8a2 2 0 0 0-2-2H2",
        ["app-window"] = "M4 4h16a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2z M10 4v4 M2 8h20 M6 4v4",
    };


    /// <summary>
    /// Brand logos (Simple Icons, CC0; 24x24 viewbox) drawn as filled shapes instead of strokes, for the model
    /// provider pickers. A provider from a plugin may also pass raw path data as its logo; drawn filled the same way.
    /// </summary>
    private static readonly Dictionary<string, string> Filled = new(StringComparer.OrdinalIgnoreCase)
    {
        ["openai"] = "M22.2819 9.8211a5.9847 5.9847 0 0 0-.5157-4.9108 6.0462 6.0462 0 0 0-6.5098-2.9A6.0651 6.0651 0 0 0 4.9807 4.1818a5.9847 5.9847 0 0 0-3.9977 2.9 6.0462 6.0462 0 0 0 .7427 7.0966 5.98 5.98 0 0 0 .511 4.9107 6.051 6.051 0 0 0 6.5146 2.9001A5.9847 5.9847 0 0 0 13.2599 24a6.0557 6.0557 0 0 0 5.7718-4.2058 5.9894 5.9894 0 0 0 3.9977-2.9001 6.0557 6.0557 0 0 0-.7475-7.0729zm-9.022 12.6081a4.4755 4.4755 0 0 1-2.8764-1.0408l.1419-.0804 4.7783-2.7582a.7948.7948 0 0 0 .3927-.6813v-6.7369l2.02 1.1686a.071.071 0 0 1 .038.052v5.5826a4.504 4.504 0 0 1-4.4945 4.4944zm-9.6607-4.1254a4.4708 4.4708 0 0 1-.5346-3.0137l.142.0852 4.783 2.7582a.7712.7712 0 0 0 .7806 0l5.8428-3.3685v2.3324a.0804.0804 0 0 1-.0332.0615L9.74 19.9502a4.4992 4.4992 0 0 1-6.1408-1.6464zM2.3408 7.8956a4.485 4.485 0 0 1 2.3655-1.9728V11.6a.7664.7664 0 0 0 .3879.6765l5.8144 3.3543-2.0201 1.1685a.0757.0757 0 0 1-.071 0l-4.8303-2.7865A4.504 4.504 0 0 1 2.3408 7.872zm16.5963 3.8558L13.1038 8.364 15.1192 7.2a.0757.0757 0 0 1 .071 0l4.8303 2.7913a4.4944 4.4944 0 0 1-.6765 8.1042v-5.6772a.79.79 0 0 0-.407-.667zm2.0107-3.0231l-.142-.0852-4.7735-2.7818a.7759.7759 0 0 0-.7854 0L9.409 9.2297V6.8974a.0662.0662 0 0 1 .0284-.0615l4.8303-2.7866a4.4992 4.4992 0 0 1 6.6802 4.66zM8.3065 12.863l-2.02-1.1638a.0804.0804 0 0 1-.038-.0567V6.0742a4.4992 4.4992 0 0 1 7.3757-3.4537l-.142.0805L8.704 5.459a.7948.7948 0 0 0-.3927.6813zm1.0976-2.3654l2.602-1.4998 2.6069 1.4998v2.9994l-2.5974 1.4997-2.6067-1.4997Z",
        ["anthropic"] = "M17.3041 3.541h-3.6718l6.696 16.918H24Zm-10.6082 0L0 20.459h3.7442l1.3693-3.5527h7.0052l1.3693 3.5528h3.7442L10.5363 3.5409Zm-.3712 10.2232 2.2914-5.9456 2.2914 5.9456Z",
        ["claude"] = "m4.7144 15.9555 4.7174-2.6471.079-.2307-.079-.1275h-.2307l-.7893-.0486-2.6956-.0729-2.3375-.0971-2.2646-.1214-.5707-.1215-.5343-.7042.0546-.3522.4797-.3218.686.0608 1.5179.1032 2.2767.1578 1.6514.0972 2.4468.255h.3886l.0546-.1579-.1336-.0971-.1032-.0972L6.973 9.8356l-2.55-1.6879-1.3356-.9714-.7225-.4918-.3643-.4614-.1578-1.0078.6557-.7225.8803.0607.2246.0607.8925.686 1.9064 1.4754 2.4893 1.8336.3643.3035.1457-.1032.0182-.0728-.164-.2733-1.3539-2.4467-1.445-2.4893-.6435-1.032-.17-.6194c-.0607-.255-.1032-.4674-.1032-.7285L6.287.1335 6.6997 0l.9957.1336.419.3642.6192 1.4147 1.0018 2.2282 1.5543 3.0296.4553.8985.2429.8318.091.255h.1579v-.1457l.1275-1.706.2368-2.0947.2307-2.6957.0789-.7589.3764-.9107.7468-.4918.5828.2793.4797.686-.0668.4433-.2853 1.8517-.5586 2.9021-.3643 1.9429h.2125l.2429-.2429.9835-1.3053 1.6514-2.0643.7286-.8196.85-.9046.5464-.4311h1.0321l.759 1.1293-.34 1.1657-1.0625 1.3478-.8804 1.1414-1.2628 1.7-.7893 1.36.0729.1093.1882-.0183 2.8535-.607 1.5421-.2794 1.8396-.3157.8318.3886.091.3946-.3278.8075-1.967.4857-2.3072.4614-3.4364.8136-.0425.0304.0486.0607 1.5482.1457.6618.0364h1.621l3.0175.2247.7892.522.4736.6376-.079.4857-1.2142.6193-1.6393-.3886-3.825-.9107-1.3113-.3279h-.1822v.1093l1.0929 1.0686 2.0035 1.8092 2.5075 2.3314.1275.5768-.3218.4554-.34-.0486-2.2039-1.6575-.85-.7468-1.9246-1.621h-.1275v.17l.4432.6496 2.3436 3.5214.1214 1.0807-.17.3521-.6071.2125-.6679-.1214-1.3721-1.9246L14.38 17.959l-1.1414-1.9428-.1397.079-.674 7.2552-.3156.3703-.7286.2793-.6071-.4614-.3218-.7468.3218-1.4753.3886-1.9246.3157-1.53.2853-1.9004.17-.6314-.0121-.0425-.1397.0182-1.4328 1.9672-2.1796 2.9446-1.7243 1.8456-.4128.164-.7164-.3704.0667-.6618.4008-.5889 2.386-3.0357 1.4389-1.882.929-1.0868-.0062-.1579h-.0546l-6.3385 4.1164-1.1293.1457-.4857-.4554.0608-.7467.2307-.2429 1.9064-1.3114Z",
        ["deepseek"] = "M23.748 4.651c-.254-.124-.364.113-.512.233-.051.04-.094.09-.137.137-.372.397-.806.657-1.373.626-.829-.046-1.537.214-2.163.848-.133-.782-.575-1.248-1.247-1.548-.352-.155-.708-.311-.955-.65-.172-.24-.219-.509-.305-.774-.055-.16-.11-.323-.293-.35-.2-.031-.278.136-.356.276-.313.572-.434 1.202-.422 1.84.027 1.436.633 2.58 1.838 3.393.137.094.172.187.129.323-.082.28-.18.553-.266.833-.055.179-.137.218-.328.14a5.5 5.5 0 0 1-1.737-1.179c-.857-.828-1.631-1.743-2.597-2.46a12 12 0 0 0-.689-.47c-.985-.957.13-1.743.387-1.836.27-.098.094-.433-.778-.428-.872.003-1.67.295-2.687.685a3 3 0 0 1-.465.136 9.6 9.6 0 0 0-2.883-.101c-1.885.21-3.39 1.1-4.497 2.622C.082 8.776-.231 10.854.152 13.02c.403 2.284 1.568 4.175 3.36 5.653 1.857 1.533 3.997 2.284 6.438 2.14 1.482-.085 3.132-.284 4.994-1.86.47.234.962.328 1.78.398.629.058 1.235-.031 1.705-.129.735-.155.684-.836.418-.961-2.155-1.004-1.682-.595-2.112-.926 1.095-1.295 2.768-3.598 3.284-6.733.05-.346.115-.834.108-1.114-.004-.171.035-.238.23-.257a4.2 4.2 0 0 0 1.545-.475c1.397-.763 1.96-2.016 2.093-3.517.02-.23-.004-.467-.247-.588M11.58 18.168c-2.088-1.642-3.101-2.183-3.52-2.16-.39.024-.32.472-.234.763.09.288.207.487.371.74.114.167.192.416-.113.603-.673.416-1.842-.14-1.897-.168-1.361-.801-2.5-1.86-3.301-3.306-.775-1.393-1.225-2.888-1.299-4.482-.02-.385.094-.522.477-.592a4.7 4.7 0 0 1 1.53-.038c2.131.311 3.946 1.264 5.467 2.774.868.86 1.525 1.887 2.202 2.89.72 1.066 1.494 2.082 2.48 2.915.348.291.626.513.892.677-.802.09-2.14.109-3.055-.615zm1.001-6.44a.306.306 0 0 1 .415-.287.3.3 0 0 1 .113.074.3.3 0 0 1 .086.214c0 .17-.136.307-.308.307a.303.303 0 0 1-.306-.307m3.11 1.596c-.2.081-.4.151-.591.16a1.25 1.25 0 0 1-.798-.254c-.274-.23-.47-.358-.551-.758a1.7 1.7 0 0 1 .015-.588c.07-.327-.007-.537-.238-.727-.188-.156-.426-.199-.689-.199a.6.6 0 0 1-.254-.078.253.253 0 0 1-.114-.358 1 1 0 0 1 .192-.21c.356-.202.767-.136 1.146.016.352.144.618.408 1.001.782.392.451.462.576.685.915.176.264.336.536.446.848.066.194-.02.353-.25.45",
        ["ollama"] = "M16.361 10.26a.894.894 0 0 0-.558.47l-.072.148.001.207c0 .193.004.217.059.353.076.193.152.312.291.448.24.238.51.3.872.205a.86.86 0 0 0 .517-.436.752.752 0 0 0 .08-.498c-.064-.453-.33-.782-.724-.897a1.06 1.06 0 0 0-.466 0zm-9.203.005c-.305.096-.533.32-.65.639a1.187 1.187 0 0 0-.06.52c.057.309.31.59.598.667.362.095.632.033.872-.205.14-.136.215-.255.291-.448.055-.136.059-.16.059-.353l.001-.207-.072-.148a.894.894 0 0 0-.565-.472 1.02 1.02 0 0 0-.474.007Zm4.184 2c-.131.071-.223.25-.195.383.031.143.157.288.353.407.105.063.112.072.117.136.004.038-.01.146-.029.243-.02.094-.036.194-.036.222.002.074.07.195.143.253.064.052.076.054.255.059.164.005.198.001.264-.03.169-.082.212-.234.15-.525-.052-.243-.042-.28.087-.355.137-.08.281-.219.324-.314a.365.365 0 0 0-.175-.48.394.394 0 0 0-.181-.033c-.126 0-.207.03-.355.124l-.085.053-.053-.032c-.219-.13-.259-.145-.391-.143a.396.396 0 0 0-.193.032zm.39-2.195c-.373.036-.475.05-.654.086-.291.06-.68.195-.951.328-.94.46-1.589 1.226-1.787 2.114-.04.176-.045.234-.045.53 0 .294.005.357.043.524.264 1.16 1.332 2.017 2.714 2.173.3.033 1.596.033 1.896 0 1.11-.125 2.064-.727 2.493-1.571.114-.226.169-.372.22-.602.039-.167.044-.23.044-.523 0-.297-.005-.355-.045-.531-.288-1.29-1.539-2.304-3.072-2.497a6.873 6.873 0 0 0-.855-.031zm.645.937a3.283 3.283 0 0 1 1.44.514c.223.148.537.458.671.662.166.251.26.508.303.82.02.143.01.251-.043.482-.08.345-.332.705-.672.957a3.115 3.115 0 0 1-.689.348c-.382.122-.632.144-1.525.138-.582-.006-.686-.01-.853-.042-.57-.107-1.022-.334-1.35-.68-.264-.28-.385-.535-.45-.946-.03-.192.025-.509.137-.776.136-.326.488-.73.836-.963.403-.269.934-.46 1.422-.512.187-.02.586-.02.773-.002zm-5.503-11a1.653 1.653 0 0 0-.683.298C5.617.74 5.173 1.666 4.985 2.819c-.07.436-.119 1.04-.119 1.503 0 .544.064 1.24.155 1.721.02.107.031.202.023.208a8.12 8.12 0 0 1-.187.152 5.324 5.324 0 0 0-.949 1.02 5.49 5.49 0 0 0-.94 2.339 6.625 6.625 0 0 0-.023 1.357c.091.78.325 1.438.727 2.04l.13.195-.037.064c-.269.452-.498 1.105-.605 1.732-.084.496-.095.629-.095 1.294 0 .67.009.803.088 1.266.095.555.288 1.143.503 1.534.071.128.243.393.264.407.007.003-.014.067-.046.141a7.405 7.405 0 0 0-.548 1.873c-.062.417-.071.552-.071.991 0 .56.031.832.148 1.279L3.42 24h1.478l-.05-.091c-.297-.552-.325-1.575-.068-2.597.117-.472.25-.819.498-1.296l.148-.29v-.177c0-.165-.003-.184-.057-.293a.915.915 0 0 0-.194-.25 1.74 1.74 0 0 1-.385-.543c-.424-.92-.506-2.286-.208-3.451.124-.486.329-.918.544-1.154a.787.787 0 0 0 .223-.531c0-.195-.07-.355-.224-.522a3.136 3.136 0 0 1-.817-1.729c-.14-.96.114-2.005.69-2.834.563-.814 1.353-1.336 2.237-1.475.199-.033.57-.028.776.01.226.04.367.028.512-.041.179-.085.268-.19.374-.431.093-.215.165-.333.36-.576.234-.29.46-.489.822-.729.413-.27.884-.467 1.352-.561.17-.035.25-.04.569-.04.319 0 .398.005.569.04a4.07 4.07 0 0 1 1.914.997c.117.109.398.457.488.602.034.057.095.177.132.267.105.241.195.346.374.43.14.068.286.082.503.045.343-.058.607-.053.943.016 1.144.23 2.14 1.173 2.581 2.437.385 1.108.276 2.267-.296 3.153-.097.15-.193.27-.333.419-.301.322-.301.722-.001 1.053.493.539.801 1.866.708 3.036-.062.772-.26 1.463-.533 1.854a2.096 2.096 0 0 1-.224.258.916.916 0 0 0-.194.25c-.054.109-.057.128-.057.293v.178l.148.29c.248.476.38.823.498 1.295.253 1.008.231 2.01-.059 2.581a.845.845 0 0 0-.044.098c0 .006.329.009.732.009h.73l.02-.074.036-.134c.019-.076.057-.3.088-.516.029-.217.029-1.016 0-1.258-.11-.875-.295-1.57-.597-2.226-.032-.074-.053-.138-.046-.141.008-.005.057-.074.108-.152.376-.569.607-1.284.724-2.228.031-.26.031-1.378 0-1.628-.083-.645-.182-1.082-.348-1.525a6.083 6.083 0 0 0-.329-.7l-.038-.064.131-.194c.402-.604.636-1.262.727-2.04a6.625 6.625 0 0 0-.024-1.358 5.512 5.512 0 0 0-.939-2.339 5.325 5.325 0 0 0-.95-1.02 8.097 8.097 0 0 1-.186-.152.692.692 0 0 1 .023-.208c.208-1.087.201-2.443-.017-3.503-.19-.924-.535-1.658-.98-2.082-.354-.338-.716-.482-1.15-.455-.996.059-1.8 1.205-2.116 3.01a6.805 6.805 0 0 0-.097.726c0 .036-.007.066-.015.066a.96.96 0 0 1-.149-.078A4.857 4.857 0 0 0 12 3.03c-.832 0-1.687.243-2.456.698a.958.958 0 0 1-.148.078c-.008 0-.015-.03-.015-.066a6.71 6.71 0 0 0-.097-.725C8.997 1.392 8.337.319 7.46.048a2.096 2.096 0 0 0-.585-.041Zm.293 1.402c.248.197.523.759.682 1.388.03.113.06.244.069.292.007.047.026.152.041.233.067.365.098.76.102 1.24l.002.475-.12.175-.118.178h-.278c-.324 0-.646.041-.954.124l-.238.06c-.033.007-.038-.003-.057-.144a8.438 8.438 0 0 1 .016-2.323c.124-.788.413-1.501.696-1.711.067-.05.079-.049.157.013zm9.825-.012c.17.126.358.46.498.888.28.854.36 2.028.212 3.145-.019.14-.024.151-.057.144l-.238-.06a3.693 3.693 0 0 0-.954-.124h-.278l-.119-.178-.119-.175.002-.474c.004-.669.066-1.19.214-1.772.157-.623.434-1.185.68-1.382.078-.062.09-.063.159-.012z",
    };

    /// <summary>Raw SVG path data handed in place of a name (long, starts with a move-to, has coordinates); drawn filled.</summary>
    private static bool IsPathData(string name) => name.Length > 10 && name[0] is 'M' or 'm' && !Data.ContainsKey(name) && name.Any(char.IsDigit);

    // ---- plugin icons ----

    /// <summary>Icons plugins registered: name -> (SVG markup or path data, owning plugin id).</summary>
    private static readonly Dictionary<string, (string Svg, string Owner)> Registered = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Make <paramref name="svg"/> (SVG markup or path data) available as <paramref name="name"/> everywhere an icon is
    /// taken. Built-in names cannot be replaced, nor another plugin's; the same plugin may register a name again.
    /// Returns the reason when refused (also for markup that does not draw), else null.
    /// </summary>
    public static string? Register(string name, string svg, string owner)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim() != name || SvgIcon.IsMarkup(name) || IsPathData(name))
            return "图标名不能为空、不能以空白开头或结尾，也不能是 SVG 或 path 数据";
        if (Data.ContainsKey(name) || Filled.ContainsKey(name)) return $"「{name}」是内置图标名";
        try { if (PartsFor(svg, out bool known).Length == 0 || !known) return "不是 SVG 或 path 数据"; }
        catch (FormatException ex) { return ex.Message; }
        lock (Registered)
        {
            if (Registered.TryGetValue(name, out var had) && !string.Equals(had.Owner, owner, StringComparison.OrdinalIgnoreCase))
                return $"「{name}」已被插件 {had.Owner} 注册";
            Registered[name] = (svg, owner);
        }
        Forget(name);
        return null;
    }

    /// <summary>Drop the icons a plugin registered (it was stopped or unloaded); things still showing them fall back to a circle.</summary>
    public static void Unregister(string owner)
    {
        List<string> names;
        lock (Registered)
        {
            names = Registered.Where(kv => string.Equals(kv.Value.Owner, owner, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToList();
            foreach (var n in names) Registered.Remove(n);
        }
        foreach (var n in names) Forget(n);
    }

    /// <summary>Clear the caches of a name whose drawing changed.</summary>
    private static void Forget(string name)
    {
        lock (Cache) { Cache.Remove(name); PartCache.Remove(name); }
        lock (BitmapCache)
            foreach (var k in BitmapCache.Keys.Where(k => k.StartsWith(name + "|", StringComparison.OrdinalIgnoreCase)).ToList()) BitmapCache.Remove(k);
    }

    private static readonly Dictionary<string, Geometry> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, IconPart[]> PartCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, BitmapSource> BitmapCache = new(StringComparer.Ordinal);

    /// <summary>The shapes of an icon value, in 24x24 icon units; unknown or broken values draw a circle.</summary>
    private static IconPart[] Parts(string? name)
    {
        name = string.IsNullOrWhiteSpace(name) ? "circle" : name;
        lock (Cache)
        {
            if (PartCache.TryGetValue(name, out var cached)) return cached;
            IconPart[] parts;
            try
            {
                string? svg;
                lock (Registered) svg = Registered.TryGetValue(name, out var r) ? r.Svg : null;
                parts = PartsFor(svg ?? name, out bool known);
                if (!known) parts = PartsFor("circle", out _);
            }
            catch (Exception ex)
            {
                Log.Warn($"icon '{(name.Length > 60 ? name[..60] + "…" : name)}' failed to parse: {ex.Message}");
                parts = PartsFor("circle", out _);
            }
            PartCache[name] = parts;
            return parts;
        }
    }

    /// <summary>Shapes of a built-in name, markup or path data; <paramref name="known"/> false for anything else.</summary>
    private static IconPart[] PartsFor(string value, out bool known)
    {
        known = true;
        if (Data.TryGetValue(value, out var d)) return [new IconPart(Frozen(Geometry.Parse(d)), false, 2)];
        // Logos use the SVG default fill rule (nonzero, "F1"); the parser would otherwise default to even-odd and punch holes.
        if (Filled.TryGetValue(value, out d)) return [new IconPart(Frozen(Geometry.Parse("F1 " + d)), true, 0)];
        if (SvgIcon.IsMarkup(value)) return SvgIcon.Parse(value);
        if (IsPathData(value))
        {
            try { return [new IconPart(Frozen(Geometry.Parse("F1 " + value)), true, 0)]; }
            catch (Exception ex) { throw new FormatException("path 数据无法解析：" + ex.Message, ex); }
        }
        known = false;
        return [];
    }

    private static Geometry Frozen(Geometry g) { g.Freeze(); return g; }

    /// <summary>
    /// Rasterise an icon at an exact pixel size (cached). Strokes are scaled from icon units to pixels;
    /// <paramref name="thicknessUnits"/> is the width of a standard (2-unit) line, and other widths scale with it.
    /// </summary>
    public static BitmapSource Render(string? name, int px, Color color, double thicknessUnits = 2.0)
    {
        name = string.IsNullOrWhiteSpace(name) ? "circle" : name;
        var key = $"{name}|{px}|{color}|{thicknessUnits}";
        lock (BitmapCache)
            if (BitmapCache.TryGetValue(key, out var cached)) return cached;
        int ss = px is > 0 and <= 128 ? 4 : 1;
        int hi = Math.Max(1, px * ss);
        double s = hi / 24.0;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(s, s));
            foreach (var part in Parts(name))
            {
                if (part.Fill) dc.DrawGeometry(brush, null, part.Geometry);
                if (part.Stroke > 0)
                {
                    var pen = new Pen(brush, part.Stroke * thicknessUnits / 2) { LineJoin = part.Join, StartLineCap = part.Cap, EndLineCap = part.Cap };
                    pen.Freeze();
                    dc.DrawGeometry(null, pen, part.Geometry);
                }
            }
            dc.Pop();
        }
        var rtb = new RenderTargetBitmap(hi, hi, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        BitmapSource bmp;
        if (ss == 4) bmp = Downsample4x(rtb, px);
        else { rtb.Freeze(); bmp = rtb; }
        lock (BitmapCache) BitmapCache[key] = bmp;
        return bmp;
    }

    /// <summary>Exact 4x4 box average in premultiplied Pbgra32 (64x effective AA coverage for crisp curves &amp; diagonals).</summary>
    internal static BitmapSource Downsample4x(RenderTargetBitmap hi, int px)
    {
        int hiPx = px * 4, hiStride = hiPx * 4, dstStride = px * 4;
        var src = new byte[hiPx * hiStride];
        hi.CopyPixels(src, hiStride, 0);
        var dst = new byte[px * dstStride];
        for (int y = 0; y < px; y++)
        {
            int baseY = y * 4;
            for (int x = 0; x < px; x++)
            {
                int b = 0, g = 0, r = 0, a = 0, baseX = x * 4;
                for (int dy = 0; dy < 4; dy++)
                {
                    int row = (baseY + dy) * hiStride + baseX * 4;
                    for (int dx = 0; dx < 4; dx++)
                    {
                        int i = row + dx * 4;
                        b += src[i]; g += src[i + 1]; r += src[i + 2]; a += src[i + 3];
                    }
                }
                int di = y * dstStride + x * 4;
                dst[di] = (byte)((b + 8) >> 4);
                dst[di + 1] = (byte)((g + 8) >> 4);
                dst[di + 2] = (byte)((r + 8) >> 4);
                dst[di + 3] = (byte)((a + 8) >> 4);
            }
        }
        var bmp = BitmapSource.Create(px, px, 96, 96, PixelFormats.Pbgra32, null, dst, dstStride);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>Names to offer in icon pickers: the built-in line icons, then the ones plugins registered.</summary>
    public static IEnumerable<string> Names
    {
        get
        {
            List<string> plugins;
            lock (Registered) plugins = Registered.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
            return Data.Keys.OrderBy(k => k, StringComparer.Ordinal).Concat(plugins).ToList();
        }
    }

    // Static accessors for XAML ({x:Static ui:Icons.Pencil}).
    public static Geometry ArrowUp => Get("arrow-up");
    public static Geometry ArrowDown => Get("arrow-down");
    public static Geometry Pencil => Get("pencil");
    public static Geometry Trash => Get("trash");
    public static Geometry Plus => Get("plus");
    public static Geometry MousePointer => Get("mouse-pointer");
    public static Geometry SlidersGeometry => Get("sliders");
    public static Geometry ZapGeometry => Get("zap");
    public static Geometry PuzzleGeometry => Get("puzzle");
    public static Geometry InfoGeometry => Get("info");
    public static Geometry AppWindowGeometry => Get("app-window");

    /// <summary>An icon's outline as one geometry (for a Path in XAML); <see cref="Render"/> draws it properly.</summary>
    public static Geometry Get(string? name)
    {
        name = string.IsNullOrWhiteSpace(name) ? "circle" : name;
        var parts = Parts(name);
        lock (Cache)
        {
            if (Cache.TryGetValue(name, out var g)) return g;
            Geometry geo = parts.Length == 1 ? parts[0].Geometry : new GeometryGroup { Children = new GeometryCollection(parts.Select(p => p.Geometry)) };
            geo.Freeze();
            Cache[name] = geo;
            return geo;
        }
    }
}
