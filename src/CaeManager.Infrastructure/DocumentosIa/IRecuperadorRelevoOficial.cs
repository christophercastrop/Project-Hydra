namespace CaeManager.Infrastructure.DocumentosIa;

internal interface IRecuperadorRelevoOficial
{
    Task RecuperarRelevoAsync(CancellationToken cancellationToken);
}
