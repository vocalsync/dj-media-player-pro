namespace DjMixPro.Core.Dsp;

/// <summary>Minimal in-place radix-2 complex FFT (length must be a power of two).</summary>
public static class Fft
{
    public static void Forward(float[] re, float[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2 * Math.PI / len;
            int half = len >> 1;
            for (int k = 0; k < half; k++)
            {
                float wr = (float)Math.Cos(ang * k), wi = (float)Math.Sin(ang * k);
                for (int i = k; i < n; i += len)
                {
                    int b = i + half;
                    float xr = re[b] * wr - im[b] * wi;
                    float xi = re[b] * wi + im[b] * wr;
                    re[b] = re[i] - xr; im[b] = im[i] - xi;
                    re[i] += xr; im[i] += xi;
                }
            }
        }
    }

    /// <summary>Periodic Hann window (sums to 1 at 50% overlap).</summary>
    public static float[] Hann(int n)
    {
        var w = new float[n];
        for (int i = 0; i < n; i++) w[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / n));
        return w;
    }
}
