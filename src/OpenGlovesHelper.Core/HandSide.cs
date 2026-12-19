namespace OpenGlovesHelper.Core;

public enum HandSide
{
    Left,
    Right,
}

public static class HandSideExtensions
{
    public static string ToPipeName(this HandSide hand) => hand == HandSide.Left ? "left" : "right";

    public static string ToDisplayName(this HandSide hand) => hand == HandSide.Left ? "Left" : "Right";
}
