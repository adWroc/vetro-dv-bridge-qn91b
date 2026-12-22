using System;

namespace DvBridge
{
    // Independently encoded synthetic metadata fixtures (no user video). Exercise the
    // missing two-bit full-range field, DM count alignment and compressed DM payload.
    // Previous mapping references are included only to exercise metadata parsing;
    // these fixtures are not a complete stream or proof of a reusable mapping.
    internal static class Qn91bL1Regression
    {
        internal static void SelfTest()
        {
            void Check(string encoded,bool compressed)
            {
                var b=Convert.FromBase64String(encoded);
                var m=DvRpuParser.ParseNal(b,0,b.Length,strictCrc:true);
                if(m==null||!m.Valid||!m.CrcValid||!m.HasL1||
                   m.L1MinPq!=400||m.L1MaxPq!=3079||m.L1AvgPq!=1900||
                   m.DmCompression!=(compressed?1u:0u)||m.DmBlockCount!=1||!m.UsesPreviousMapping)
                    throw new InvalidOperationException("independent L1 fixture failed");
                if(!compressed&&(m.SignalFullRangeFlag!=2||m.SourceMinPq!=7||m.SourceMaxPq!=3696))
                    throw new InvalidOperationException("full range field regression");
            }
            Check("fAEZCAkIQGI2UH6AAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAD//wAAAAwAAAwAAAwAUkAPzgFSAMAjIYDu2ANu1WfmA",false);
            Check("fAEZCAkIQGI2UX6QMAjIYDu2AM7HNhyA",true);
            byte[] bad=Convert.FromBase64String("fAEZCAkIQGI2UH6AAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAAADAD//wAAAAwAAAwAAAwAUkAPzgFSgMAjIYDu2AITFC9iA");
            if(DvRpuParser.ParseNal(bad,0,bad.Length,strictCrc:true)!=null)
                throw new InvalidOperationException("nonzero DM alignment was accepted");
        }
    }
}
