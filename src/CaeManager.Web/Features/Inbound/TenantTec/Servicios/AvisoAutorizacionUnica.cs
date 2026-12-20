namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// La ventana del primer acceso puede responder a la autorización única con «Quién lee mis documentos» ya pintada debajo. Este
/// aviso, dentro del circuito, le dice que vuelva a leer. No lleva datos: lo que se enseña sale siempre de la consulta.
/// </summary>
public sealed class AvisoAutorizacionUnica
{
    public event Action? PudoCambiar;

    public void Avisar() => PudoCambiar?.Invoke();
}
