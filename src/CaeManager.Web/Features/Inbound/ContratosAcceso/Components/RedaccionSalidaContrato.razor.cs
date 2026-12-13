using CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Integraciones.Queries.ObtenerConexionesIntegracion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Integraciones;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Services;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Components;

public partial class RedaccionSalidaContrato
{
    [Parameter, EditorRequired] public ContratoAccesoDto Contrato { get; set; } = default!;
    [Parameter] public IReadOnlyDictionary<Guid, string>? Nombres { get; set; }
    [Parameter] public Guid? RetiradaId { get; set; }
    [Parameter] public SerieDeLecturas? Serie { get; set; }
    [Parameter] public bool Ocupado { get; set; }

    private sealed record Destino(Guid Id, Guid EmpresaId, string Nombre, string Correo);
    private readonly List<Destino> _destinos = [];
    private IReadOnlyList<ConexionIntegracionListaDto>? _buzones;
    private Guid? _tenant;
    private string _buzon = string.Empty;
    private string _destino = string.Empty;
    private string _texto = string.Empty;

    internal bool HayTexto => !string.IsNullOrWhiteSpace(_texto);

    protected override async Task OnInitializedAsync()
    {
        _tenant = TenantActual.TenantId;
        if (_tenant is null || Nombres is null || !Contrato.ParticipacionesCargadas) return;
        foreach (var fila in Contrato.Participaciones)
        {
            if (fila.Estado == EstadoParticipacionContrato.Activa && (RetiradaId is null || fila.Id == RetiradaId)
                && Nombres.TryGetValue(fila.Id, out var nombre)
                && fila.CorreoComunicaciones is { } correo && CorreoDeContacto.TieneFormatoValido(correo))
                _destinos.Add(new(fila.Id, fila.EmpresaContratistaId, nombre, correo));
        }
        if (_destinos.Count == 0) return;
        if (_destinos.Count == 1) _destino = _destinos[0].Id.ToString();
        try
        {
            using var turno = await SerieDeLecturas.TomarSiHayAsync(Serie, CancellationToken.None);
            if (_tenant != TenantActual.TenantId) return;
            var conexiones = await Mediador.Send(new ObtenerConexionesIntegracionQuery(SoloPropiasYGenerales: true));
            _buzones = conexiones.Where(BuzonDisponible).ToArray();
            if (_buzones.Count == 1) _buzon = _buzones[0].Id.ToString();
        }
        catch (Exception)
        {
            _buzones = [];
        }
    }

    // Q-18. El mensaje de la Empresa no sale del buzón personal del Gestor CAE.
    private static bool BuzonDisponible(ConexionIntegracionListaDto buzon) =>
        buzon is { Estado: EstadoConexionIntegracion.Habilitada, IdentidadSinVerificar: false, GestorPropietarioId: null };

    internal bool Preparar(out MensajeSalidaContrato? mensaje)
    {
        mensaje = null;
        if (!HayTexto) return true;
        if (_tenant is not { } tenant || tenant != TenantActual.TenantId || !Guid.TryParse(_buzon, out var buzon)
            || _buzones?.Any(b => b.Id == buzon) != true
            || _destinos.Find(d => d.Id.ToString() == _destino) is not { } destino) return false;

        var comando = new EnviarMensajeNuevoCommand(buzon, [destino.Correo], Textos["AsuntoMensaje"],
            RedactarMensajeDrawer.TextoPlanoAHtml(_texto), EmpresaId: destino.EmpresaId);
        mensaje = new(tenant, Contrato.Id, RetiradaId.HasValue, comando);
        return true;
    }
}
