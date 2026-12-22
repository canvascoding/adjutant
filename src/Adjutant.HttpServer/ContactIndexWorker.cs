using Adjutant.Core.Services;

namespace Adjutant.HttpServer;

internal sealed class ContactIndexWorker(MailContactIndex index, IHostEnvironment env, IConfiguration config)
    : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Only the isolated integration lab can accelerate the schedule.
        var lab = env.IsEnvironment("Testing") && config.GetValue<bool>("FastContactIndex");
        return index.RunAsync(lab ? TimeSpan.FromSeconds(2) : TimeSpan.FromMinutes(5),
            lab ? TimeSpan.FromSeconds(6) : TimeSpan.FromMinutes(30), stoppingToken);
    }
}
