using CoreVeyX.Core.Analytics;
using CoreVeyX.Core.Models;

namespace CoreVeyX.Core.Services;

public interface ICrashEventCorrelator
{
    IncidentScan Scan(BlackBoxRecorderService blackBox, int lookbackDays = 14, int maxEvents = 40);
}
