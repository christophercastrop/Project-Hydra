namespace CaeManager.Web.Features.Integraciones;

/// <summary>Un Gestor CAE que se puede elegir como propietario de un buzón personal.</summary>
public sealed record GestorParaElegir(Guid Id, string NombreCompleto);

/// <summary>
/// Elección de propietario del buzón de Microsoft 365 que comparten los formularios POST de Conexiones y Buzones.
/// Los campos de Empresa cliente, Gestor CAE y buzón compartido se excluyen en la interfaz.
/// <c>ConectarMicrosoft365Endpoints</c> autoriza y valida los valores enviados.
/// </summary>
public sealed class SeleccionPropietarioBuzon
{
    public const string RutaConectar = "/integraciones/conectar-microsoft365";

    public Guid? EmpresaSeleccionadaId { get; private set; }

    public Guid? GestorPropietarioId { get; private set; }

    public string BuzonCompartido { get; private set; } = string.Empty;

    public bool HayBuzonCompartido => !string.IsNullOrWhiteSpace(BuzonCompartido);

    public bool HayEleccion => EmpresaSeleccionadaId is not null || GestorPropietarioId is not null || HayBuzonCompartido;

    /// <summary>Un buzón compartido nunca es el buzón personal de un Gestor CAE: escribir uno limpia esa elección.</summary>
    public void FijarBuzonCompartido(string valor)
    {
        BuzonCompartido = valor;
        if (!string.IsNullOrWhiteSpace(valor)) GestorPropietarioId = null;
    }

    /// <summary>Empresa sin rol CAE y buzón personal son mutuamente excluyentes — elegir uno limpia el otro.</summary>
    public void SeleccionarCliente(string valor)
    {
        EmpresaSeleccionadaId = Guid.TryParse(valor, out var clienteId) ? clienteId : null;
        if (EmpresaSeleccionadaId is not null) GestorPropietarioId = null;
    }

    public void SeleccionarGestorPropietario(string valor)
    {
        GestorPropietarioId = Guid.TryParse(valor, out var id) ? id : null;
        if (GestorPropietarioId is not null) EmpresaSeleccionadaId = null;
    }

    public void Limpiar()
    {
        EmpresaSeleccionadaId = null;
        GestorPropietarioId = null;
        BuzonCompartido = string.Empty;
    }

    public string? BuzonCompartidoParaEnviar => HayBuzonCompartido ? BuzonCompartido.Trim() : null;
}
