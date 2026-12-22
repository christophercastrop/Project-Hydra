using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Plataforma;

namespace CaeManager.Application.Tests.Common;

/// <summary>
/// La <see cref="LecturaConVisibilidad"/> real sobre el contexto dado, sin Sesión Privilegiada seleccionada y sin memorias que
/// descartar: abre la instantánea y nada más. La prueba que mida el descarte o la revalidación monta la suya.
/// </summary>
public static class LecturaConVisibilidadPruebas
{
    public static LecturaConVisibilidad Sobre(IComunicacionesQueryContext contexto) =>
        new(contexto, new InvalidadorAlcanceInerte(), [], new SesionPrivilegiadaAusente(), new CoordenadaSesionPrivilegiadaAusente());
}
