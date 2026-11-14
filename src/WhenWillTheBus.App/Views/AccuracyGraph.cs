// SPDX-License-Identifier: GPL-3.0-or-later

using WhenWillTheBus.Core.Prediction;

namespace WhenWillTheBus.App.Views;

/// <summary>
/// How far off the estimate was at each minute before the bus came, ending at
/// the arrival: the shaded band is where 8 runs in 10 fell, the line the
/// middle of them. The same graph the worker's page draws.
/// </summary>
public sealed class AccuracyGraph : GraphicsView
{
    public AccuracyGraph(IReadOnlyList<AccuracyRow> rows)
    {
        Drawable = new Painter(rows);
        HeightRequest = 190;
        Margin = new Thickness(0, 4, 0, 2);
    }

    private sealed class Painter(IReadOnlyList<AccuracyRow> rows) : IDrawable
    {
        private const float Left = 66, Right = 10, Top = 8, Bottom = 22;

        public void Draw(ICanvas canvas, RectF dirty)
        {
            if (rows.Count < 2)
            {
                return;
            }

            int furthest = rows[0].MinutesOut;
            double reach = Math.Max(2, Math.Ceiling(rows.Max(row => Math.Max(Math.Abs(row.LowSeconds), Math.Abs(row.HighSeconds))) / 60.0));
            int step = reach > 6 ? (int)Math.Ceiling(reach / 3) : reach > 3 ? 2 : 1;
            reach = Math.Ceiling(reach / step) * step;

            float width = dirty.Width, height = dirty.Height;
            float X(int minutes) => Left + ((furthest - minutes) * (width - Left - Right) / Math.Max(1, furthest));
            float Y(int seconds) => (float)(Top + ((reach - (seconds / 60.0)) * (height - Top - Bottom) / (2 * reach)));

            canvas.FontSize = 10;
            canvas.FontColor = Theme.TextDim;

            // Counted out from zero, so "on time" is always a line of its own.
            for (int minute = -(int)reach; minute <= reach; minute += step)
            {
                float y = Y(minute * 60);
                canvas.StrokeColor = minute == 0 ? Theme.TextDim : Theme.Ink600;
                canvas.StrokeSize = 1;
                canvas.DrawLine(Left, y, width - Right, y);
                string label = minute == 0 ? "on time" : minute > 0 ? $"{minute}m late" : $"{-minute}m early";
                canvas.DrawString(label, 0, y - 7, Left - 6, 14, HorizontalAlignment.Right, VerticalAlignment.Center);
            }

            int tick = furthest > 30 ? 10 : 5;
            for (int minute = 0; minute <= furthest; minute += tick)
            {
                float x = X(minute);
                if (minute == 0)
                {
                    canvas.DrawString("arrived", x - 60, height - 16, 60, 14, HorizontalAlignment.Right, VerticalAlignment.Center);
                }
                else
                {
                    canvas.DrawString($"{minute}m", x - 20, height - 16, 40, 14, HorizontalAlignment.Center, VerticalAlignment.Center);
                }
            }

            PathF band = new();
            band.MoveTo(X(rows[0].MinutesOut), Y(rows[0].HighSeconds));
            foreach (AccuracyRow row in rows.Skip(1))
            {
                band.LineTo(X(row.MinutesOut), Y(row.HighSeconds));
            }

            foreach (AccuracyRow row in rows.Reverse())
            {
                band.LineTo(X(row.MinutesOut), Y(row.LowSeconds));
            }

            band.Close();
            canvas.FillColor = Theme.Far.WithAlpha(0.3f);
            canvas.FillPath(band);

            PathF middle = new();
            middle.MoveTo(X(rows[0].MinutesOut), Y(rows[0].MidSeconds));
            foreach (AccuracyRow row in rows.Skip(1))
            {
                middle.LineTo(X(row.MinutesOut), Y(row.MidSeconds));
            }

            canvas.StrokeColor = Theme.Far;
            canvas.StrokeSize = 2.5f;
            canvas.StrokeLineJoin = LineJoin.Round;
            canvas.DrawPath(middle);
        }
    }
}
