namespace Toolbox.Documents.Pdf;

/// <summary>
/// Maps between the API frame (PDF points, origin at the TOP-LEFT of the page as displayed,
/// i.e. after /Rotate and relative to the CropBox) and PDF user space (origin bottom-left, unrotated).
/// </summary>
public readonly record struct PageFrame(double X0, double Y0, double X1, double Y1, int Rotate)
{
    public static PageFrame Create(double x0, double y0, double x1, double y1, int rotate)
    {
        int r = ((rotate % 360) + 360) % 360;
        if (r % 90 != 0) r = 0;
        return new PageFrame(Math.Min(x0, x1), Math.Min(y0, y1), Math.Max(x0, x1), Math.Max(y0, y1), r);
    }

    /// <summary>Displayed width in points.</summary>
    public double Width => Rotate % 180 == 0 ? X1 - X0 : Y1 - Y0;

    /// <summary>Displayed height in points.</summary>
    public double Height => Rotate % 180 == 0 ? Y1 - Y0 : X1 - X0;

    /// <summary>API (top-left, displayed) point to PDF user space.</summary>
    public (double X, double Y) ToUser(double x, double y) => Rotate switch
    {
        90 => (X0 + y, Y0 + x),
        180 => (X1 - x, Y0 + y),
        270 => (X1 - y, Y1 - x),
        _ => (X0 + x, Y1 - y),
    };

    /// <summary>PDF user space point to API (top-left, displayed) point.</summary>
    public (double X, double Y) FromUser(double x, double y) => Rotate switch
    {
        90 => (y - Y0, x - X0),
        180 => (X1 - x, y - Y0),
        270 => (Y1 - y, X1 - x),
        _ => (x - X0, Y1 - y),
    };

    /// <summary>API rectangle to a user-space rectangle (left, bottom, right, top).</summary>
    public UserRect ToUser(RectPt r)
    {
        var a = ToUser(r.X, r.Y);
        var b = ToUser(r.X + r.W, r.Y + r.H);
        return new UserRect(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
    }

    /// <summary>User-space rectangle to an API rectangle.</summary>
    public RectPt FromUser(UserRect u)
    {
        var a = FromUser(u.Left, u.Bottom);
        var b = FromUser(u.Right, u.Top);
        double x = Math.Min(a.X, b.X), y = Math.Min(a.Y, b.Y);
        return new RectPt(x, y, Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
    }

    /// <summary>Direction of "displayed right" in user space, as an angle in degrees (counter-clockwise).</summary>
    public double TextAngle => Rotate;
}

/// <summary>Rectangle in PDF user space (y up).</summary>
public readonly record struct UserRect(double Left, double Bottom, double Right, double Top)
{
    public double Width => Right - Left;
    public double Height => Top - Bottom;
    public UserRect Inflate(double d) => new(Left - d, Bottom - d, Right + d, Top + d);
    public UserRect Union(UserRect o) => new(Math.Min(Left, o.Left), Math.Min(Bottom, o.Bottom), Math.Max(Right, o.Right), Math.Max(Top, o.Top));
    public static UserRect Bounds(IEnumerable<(double X, double Y)> pts)
    {
        double l = double.MaxValue, b = double.MaxValue, r = double.MinValue, t = double.MinValue;
        foreach (var (x, y) in pts) { l = Math.Min(l, x); b = Math.Min(b, y); r = Math.Max(r, x); t = Math.Max(t, y); }
        return new UserRect(l, b, r, t);
    }
}
