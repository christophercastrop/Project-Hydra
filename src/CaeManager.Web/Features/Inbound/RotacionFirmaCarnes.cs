using CaeManager.Application.Plataforma;
using CaeManager.Application.Inbound.CredencialesAcceso.Commands.RotarClaveFirmaCredenciales;
using CaeManager.Domain.Common;
using CaeManager.Web.Features.Plataforma;
using MediatR;

namespace CaeManager.Web.Features.Inbound;

public sealed class RotacionFirmaCarnes(IMediator mediator) : IRotacionFirmaCarnes
{
    public Task<Result> RotarAsync(bool emergencia, string motivo, ClaveCarnesObservada esperada) =>
        mediator.Send(new RotarClaveFirmaCredencialesCommand(emergencia, motivo, esperada));
}
