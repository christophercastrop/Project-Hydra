using CaeManager.Application.Plataforma;
using CaeManager.Domain.Common;

namespace CaeManager.Web.Features.Plataforma;

/// <summary>La pantalla de Plataforma pide la rotación. Inbound envía el comando que la autoriza y audita.</summary>
public interface IRotacionFirmaCarnes
{
    Task<Result> RotarAsync(bool emergencia, string motivo, ClaveCarnesObservada esperada);
}
