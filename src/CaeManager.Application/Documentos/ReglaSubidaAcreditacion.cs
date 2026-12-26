using System.Linq.Expressions;
using CaeManager.Domain.Documentos;

namespace CaeManager.Application.Documentos;

public static class ReglaSubidaAcreditacion
{
    // Renovar deja una acreditación pendiente; un rechazo vigente no se puede reenviar.
    public static readonly Expression<Func<AcreditacionDocumentoPlataforma, bool>> SinRechazoVigente =
        acreditacion => acreditacion.Estado != EstadoAcreditacion.Rechazada;

    public static readonly Func<AcreditacionDocumentoPlataforma, bool> PermiteSubir = SinRechazoVigente.Compile();

    /// <summary>La Plataforma CAE ya la validó: confirmar una subida anterior no la devuelve a «Subida».</summary>
    public static bool YaValidada(AcreditacionDocumentoPlataforma acreditacion) => acreditacion.Estado == EstadoAcreditacion.Aceptada;
}
