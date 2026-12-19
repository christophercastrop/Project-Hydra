using CaeManager.Application.Common;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.Comunicaciones;

public sealed class DisponibilidadComunicaciones(IOptions<ComunicacionesOptions> opciones) : IDisponibilidadComunicaciones
{
    public bool EstaActivo => opciones.Value.Activo;
}