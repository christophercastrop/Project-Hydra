namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// La ventana del primer acceso puede responder a la autorización única con «Quién lee mis documentos» ya pintada debajo. Este
/// aviso, dentro del circuito, le dice que vuelva a leer. No lleva datos: lo que se enseña sale siempre de la consulta.
/// </summary>
public sealed class AvisoAutorizacionUnica
{
    public event Action? PudoCambiar;

    public void Avisar() => PudoCambiar?.Invoke();

    /// <summary>La ventana del primer acceso está guardando una respuesta: mientras tanto, la página no abre la otra vía.</summary>
    public bool EnvioEnCurso { get; private set; }

    public event Action? CambioElEnvio;

    public void MarcarEnvio(bool enCurso)
    {
        if (EnvioEnCurso == enCurso)
            return;
        EnvioEnCurso = enCurso;
        CambioElEnvio?.Invoke();
    }
}
