using System;
using System.Threading;
using System.Threading.Tasks;

namespace PS7ScriptDesk.Application.Interfaces;

public interface INativeConsoleClear
{
    Task<bool> RequestNativeClearAsync(Guid requestId, int generation, CancellationToken cancellationToken);
}
