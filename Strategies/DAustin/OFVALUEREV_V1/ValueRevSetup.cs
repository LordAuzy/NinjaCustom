using NinjaTrader.Cbi;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace NinjaTrader.Custom.Strategies.DAustin.OFVALUEREV_V1
{
    public class ValueRevSetup
    {
        public MarketPosition Direction { get; set; }
        public double ValueBoundary { get; set; }
        public double ExcursionExtreme { get; set; }
        public int ExcursionStartBar { get; set; }
        public int ReentryBar { get; set; }
        public double EntryPrice { get; set; }
        public double StopPrice { get; set; }
        public double TargetPrice { get; set; }
        public double ExcursionATR { get; set; }
        public double TargetDistanceATR { get; set; }
    }
}
