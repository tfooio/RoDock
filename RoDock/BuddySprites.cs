using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RoDock;

public enum BuddyPose { Walk1, Walk2, Run, Sleep, Alert }

/// Procedural 16x16 pixel-art sprites for Desktop Buddies.
/// Rendered once to frozen BitmapSources (zero per-frame allocations) and displayed with NearestNeighbor scaling.
public static class BuddySprites
{
    public static readonly string[] Themes = ["Christmas", "Classic", "Cats", "Bots"];

    // Distinct per-alt accent colours so multiple alts walking on the taskbar are easy to tell apart.
    static readonly uint[] Accents =
    [
        0xFF_E53935, // festive red
        0xFF_2EA8FF, // glacier blue
        0xFF_34C759, // holly green
        0xFF_FF9F0A, // warm gold
        0xFF_AF52DE, // berry purple
        0xFF_FF6B8B, // cozy pink
        0xFF_00D4B4, // mint cyan
        0xFF_FF7A45, // tangerine
    ];

    static readonly uint[] CatFurs =
    [
        0xFF_F5A65B, // ginger tabby
        0xFF_E8ECF2, // snow white
        0xFF_5C6470, // tuxedo grey
        0xFF_D8B48A, // cream
        0xFF_8D6E63, // cocoa
        0xFF_9AA5B4, // silver blue
    ];

    public static BitmapSource Render(string theme, BuddyPose pose, long userId, bool flipX = false)
    {
        var idx = (int)(Math.Abs(userId) % Accents.Length);
        var accent = Accents[idx];
        var fur = CatFurs[(int)(Math.Abs(userId) % CatFurs.Length)];

        var grid = theme switch
        {
            "Cats" => CatGrid(pose),
            "Bots" => BotGrid(pose),
            "Classic" => BlockyGrid(pose, santaHat: false),
            _ => BlockyGrid(pose, santaHat: true), // Christmas / Winter
        };

        var palette = theme switch
        {
            "Cats" => new Dictionary<char, uint>
            {
                ['.'] = 0x00_000000,
                ['K'] = 0xFF_141418, // dark outline
                ['B'] = fur,         // fur body
                ['W'] = 0xFF_FFFFFF, // belly / paws / muzzle
                ['P'] = 0xFF_FF8FA3, // ears / nose
                ['E'] = 0xFF_141418, // eyes
                ['A'] = accent,      // collar / scarf
                ['H'] = 0xFF_E53935, // hat accent
            },
            "Bots" => new Dictionary<char, uint>
            {
                ['.'] = 0x00_000000,
                ['K'] = 0xFF_121318, // outline
                ['B'] = 0xFF_8E99A8, // chassis steel
                ['L'] = 0xFF_C4CDD9, // highlight metal
                ['D'] = 0xFF_4A5568, // dark joints
                ['A'] = accent,      // glowing visor / antenna / core
                ['W'] = 0xFF_FFFFFF, // visor glint
                ['E'] = accent,      // eyes
            },
            "Classic" => new Dictionary<char, uint>
            {
                ['.'] = 0x00_000000,
                ['K'] = 0xFF_141418, // outline
                ['Y'] = 0xFF_FFD93D, // classic yellow head & arms
                ['A'] = accent,      // torso shirt
                ['G'] = 0xFF_5CB85C, // classic green legs
                ['W'] = 0xFF_FFFFFF, // highlight
                ['R'] = 0xFF_E53935, // unused
                ['E'] = 0xFF_141418, // eyes
            },
            _ => new Dictionary<char, uint> // Christmas
            {
                ['.'] = 0x00_000000,
                ['K'] = 0xFF_141418, // outline
                ['R'] = 0xFF_E53935, // santa hat red
                ['W'] = 0xFF_FFFFFF, // hat pom & trim
                ['Y'] = 0xFF_FFE0B2, // face
                ['A'] = accent,      // cozy sweater / scarf
                ['G'] = 0xFF_2E7D32, // winter pants
                ['E'] = 0xFF_141418, // eyes
            },
        };

        const int w = 16, h = 16;
        var pixels = new uint[w * h];
        for (var y = 0; y < h; y++)
        {
            var row = grid[y];
            for (var x = 0; x < w; x++)
            {
                var sx = flipX ? (w - 1 - x) : x;
                var ch = sx < row.Length ? row[sx] : '.';
                pixels[y * w + x] = palette.TryGetValue(ch, out var c) ? c : 0;
            }
        }

        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
        bmp.Freeze();
        return bmp;
    }

    static string[] BlockyGrid(BuddyPose pose, bool santaHat)
    {
        string[] hat = santaHat
            ? [
                ".....KKK........",
                "....KWWWK.......",
                "....KWWKRRK.....",
                ".....KKRRRRK....",
                "...KKWWWWWWKK...",
              ]
            : [
                "................",
                "................",
                "................",
                "................",
                "....KKKKKKKK....",
              ];

        return pose switch
        {
            BuddyPose.Sleep =>
            [
                "................",
                "................",
                "................",
                "................",
                "................",
                "................",
                santaHat ? "..KKK..........." : "................",
                santaHat ? ".KWWKRRKK......." : "................",
                "....KWWWWKKK....",
                "...KYYYYYYYYK...",
                "..KYKEEYYKEEYK..",
                "..KYYYYYYYYYYK..",
                ".KKAAAAAAAAAAKK.",
                ".KAAAAGGGAAAAAK.",
                "..KKKKKKKKKKKK..",
                "................",
            ],
            BuddyPose.Alert =>
            [
                hat[0],
                hat[1],
                hat[2],
                hat[3],
                hat[4],
                ".KK.KYYYYYYK.KK.",
                "KYYKKYEYYEYKKYYK",
                "KYYKKYYYYYYKKYYK",
                ".KK.KYYKKYYK.KK.",
                "....KAAAAAAK....",
                "....KAAAAAAK....",
                "....KAAAAAAK....",
                "....KGGKKGGK....",
                "....KGGKKGGK....",
                "....KKKKKKKK....",
                "................",
            ],
            BuddyPose.Run =>
            [
                hat[0],
                hat[1],
                hat[2],
                hat[3],
                hat[4],
                ".....KYYYYYYK...",
                ".....KYEYYEYK...",
                ".....KYYYYYYK...",
                "...KKKAAAAAAKK..",
                "..KYYKAAAAAAKYYK",
                "...KKKAAAAAAKK..",
                "....KGGKKKKGGK..",
                "...KGGK....KGGK.",
                "...KKK......KKK.",
                "................",
                "................",
            ],
            BuddyPose.Walk2 =>
            [
                hat[0],
                hat[1],
                hat[2],
                hat[3],
                hat[4],
                "....KYYYYYYK....",
                "....KYEYYEYK....",
                "....KYYYYYYK....",
                "..KKKAAAAAAKKK..",
                "..KYYAAAAAAYYK..",
                "..KKKAAAAAAKKK..",
                "....KGGKKGGK....",
                "...KGGK..KGGK...",
                "...KKK....KKK...",
                "................",
                "................",
            ],
            _ => // Walk1
            [
                hat[0],
                hat[1],
                hat[2],
                hat[3],
                hat[4],
                "....KYYYYYYK....",
                "....KYEYYEYK....",
                "....KYYYYYYK....",
                "..KKKAAAAAAKKK..",
                "..KYYAAAAAAYYK..",
                "..KKKAAAAAAKKK..",
                "....KGGKKGGK....",
                "....KGGKKGGK....",
                "....KKKKKKKK....",
                "................",
                "................",
            ],
        };
    }

    static string[] CatGrid(BuddyPose pose) => pose switch
    {
        BuddyPose.Sleep =>
        [
            "................",
            "................",
            "................",
            "................",
            "................",
            "................",
            "................",
            "...KK......KK...",
            "..KPPK....KPPK..",
            "..KBBKKKKKKBBK..",
            ".KBBBBBBBBBBBBK.",
            ".KBKKEBPPBEKKBK.",
            ".KBBWWWWWWWWBBK.",
            ".KBBAAAAAAAAABK.",
            "..KKKKKKKKKKKK..",
            "................",
        ],
        BuddyPose.Alert =>
        [
            "................",
            "...KK......KK...",
            "..KBPK....KPBK..",
            "..KBBKKKKKKBBK..",
            "..KBBBBBBBBBBK..",
            "..KBEBBBBBBBEK..",
            "..KBBWBPBWWBBK..",
            "...KKAAAAAAKK...",
            "..KBBBBBBBBBBK..",
            "..KBBWWWWWWBBK..",
            "..KBBBBBBBBBBK..",
            "...KWWK..KWWK...",
            "...KWWK..KWWK...",
            "...KKK....KKK...",
            "................",
            "................",
        ],
        BuddyPose.Run =>
        [
            "................",
            "....KK....KK....",
            "...KBPK..KPBK...",
            "...KBBKKKKBBK...",
            "...KBBBBBBBBK...",
            "...KBEBBBBBEK...",
            "KK.KBBBPBBBBK...",
            "KBKKAAAAAAAAKK..",
            ".KBBBBBBBBBBBBK.",
            "..KBBWWWWWWBBK..",
            "..KWWKK..KKWWK..",
            ".KWWK......KWWK.",
            ".KKK........KKK.",
            "................",
            "................",
            "................",
        ],
        BuddyPose.Walk2 =>
        [
            "................",
            "...KK......KK...",
            "..KBPK....KPBK..",
            "..KBBKKKKKKBBK..",
            "..KBBBBBBBBBBK..",
            "..KBEBBBBBBBEK..",
            "..KBBWBPBWWBBK..",
            "KK.KKAAAAAAKK...",
            "KBKKBBBBBBBBK...",
            ".KKKBBWWWWBBK...",
            "...KBBBBBBBBK...",
            "..KWWK....KWWK..",
            "..KKK......KKK..",
            "................",
            "................",
            "................",
        ],
        _ => // Walk1
        [
            "................",
            "...KK......KK...",
            "..KBPK....KPBK..",
            "..KBBKKKKKKBBK..",
            "..KBBBBBBBBBBK..",
            "..KBEBBBBBBBEK..",
            "..KBBWBPBWWBBK..",
            "KK.KKAAAAAAKK...",
            "KBKKBBBBBBBBK...",
            ".KKKBBWWWWBBK...",
            "...KBBBBBBBBK...",
            "...KWWK..KWWK...",
            "...KKK....KKK...",
            "................",
            "................",
            "................",
        ],
    };

    static string[] BotGrid(BuddyPose pose) => pose switch
    {
        BuddyPose.Sleep =>
        [
            "................",
            "................",
            "................",
            "................",
            "................",
            "................",
            ".......KK.......",
            "......KAAK......",
            ".......KK.......",
            "...KKKKKKKKKK...",
            "..KLLLLLLLLLLK..",
            "..KLDDDDDDDDLK..",
            "..KBBBBBBBBBBK..",
            "..KDDDAAAADDDK..",
            "...KKKKKKKKKK...",
            "................",
        ],
        BuddyPose.Alert =>
        [
            ".......KK.......",
            "......KAAK......",
            ".......KK.......",
            "...KKKKKKKKKK...",
            "..KLLLLLLLLLLK..",
            "..KLAAAWWAAALK..",
            "..KLLLLLLLLLLK..",
            ".KKKBBBBBBBBKKK.",
            "KDDKBBBAAABBKDDK",
            ".KKKBBBBBBBBKKK.",
            "....KDDKKDDK....",
            "....KDDKKDDK....",
            "....KKKKKKKK....",
            "................",
            "................",
            "................",
        ],
        BuddyPose.Run =>
        [
            "........KK......",
            ".......KAAK.....",
            "........KK......",
            "....KKKKKKKKKK..",
            "...KLLLLLLLLLLK.",
            "...KLAAAWWAAALK.",
            "...KLLLLLLLLLLK.",
            "..KKBBBBBBBBKK..",
            ".KDDKBBAAABBKDDK",
            "..KKBBBBBBBBKK..",
            "...KDDKKKKDDK...",
            "..KDDK....KDDK..",
            "..KKK......KKK..",
            "................",
            "................",
            "................",
        ],
        BuddyPose.Walk2 =>
        [
            ".......KK.......",
            "......KAAK......",
            ".......KK.......",
            "...KKKKKKKKKK...",
            "..KLLLLLLLLLLK..",
            "..KLAAAWWAAALK..",
            "..KLLLLLLLLLLK..",
            "..KKBBBBBBBBKK..",
            "..KDBBBAAABBDK..",
            "..KKBBBBBBBBKK..",
            "...KDDK..KDDK...",
            "..KDDK....KDDK..",
            "..KKK......KKK..",
            "................",
            "................",
            "................",
        ],
        _ => // Walk1
        [
            ".......KK.......",
            "......KAAK......",
            ".......KK.......",
            "...KKKKKKKKKK...",
            "..KLLLLLLLLLLK..",
            "..KLAAAWWAAALK..",
            "..KLLLLLLLLLLK..",
            "..KKBBBBBBBBKK..",
            "..KDBBBAAABBDK..",
            "..KKBBBBBBBBKK..",
            "....KDDKKDDK....",
            "....KDDKKDDK....",
            "....KKKKKKKK....",
            "................",
            "................",
            "................",
        ],
    };
}
