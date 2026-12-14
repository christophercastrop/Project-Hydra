using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using MediatR;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Inbound.Reclamacion.Pages;

/// <summary>
/// «Documentación pendiente»: una fila por Empresa contratista con lo que le falta (<see cref="ReclamacionEmpresaContratistaDto.Pendientes"/>)
/// y lo que vence de hoy a 30 días (<see cref="ReclamacionEmpresaContratistaDto.Avisos"/>, con
/// <see cref="ModoAvisosVencimientoInbound.Proximos30Dias"/>; Chris, 2026-12-02, «Rango hasta 30 días»). La pantalla no calcula nada: la autoridad
/// es la de <see cref="ObtenerReclamacionRequisitosInboundQuery"/> (ValidarInbound y Asignación de Cartera), y solo agrupa por
/// documento y filtra por nombre. Lo que la Empresa contratista ya subió y espera veredicto no sale ni como pendiente ni como
/// próximo a vencer: la consulta lo quita con el índice de documentos por validar (IN-D7, Chris, 2026-11-30). Huecos declarados: sin contacto de reclamación legible ni historial de reclamaciones (Comunicaciones),
/// no hay envío, «Última reclamación», «Cuenta» ni CIF; el selector de Cliente empresarial de la maqueta falta: el DTO solo trae el Centro, no el Cliente empresarial de cada fila.
/// </summary>
public partial class DocumentacionPendiente
{
    [Inject] private IMediator Mediator { get; set; } = default!;

    private IReadOnlyList<ReclamacionEmpresaContratistaDto> _empresas = [];
    private int _participacionesSinValorar;
    private readonly HashSet<Guid> _abiertas = [];
    private bool _cargando = true;
    private bool _error;
    private string _busqueda = string.Empty;
    private int _solicitud;
    private DateOnly _hoy;

    private bool HayDatos => !_cargando && !_error && _empresas.Count > 0;

    private IReadOnlyList<ReclamacionEmpresaContratistaDto> Visibles =>
        [.. _empresas.Where(e => LogicaDocumentacionPendiente.Coincide(NombreEmpresa(e), _busqueda))];

    private string NombreEmpresa(ReclamacionEmpresaContratistaDto empresa) =>
        empresa.EmpresaContratista ?? TextosContrato["EmpresaNoDisponible"].Value;

    // Los totales son los de todas las Empresas contratistas, no los del filtro: el filtro solo encuentra una fila.
    private int TotalPendientes => _empresas.Sum(e => e.Pendientes.Count);

    private int TotalProximos => _empresas.Sum(e => e.Avisos.Count);

    protected override Task OnInitializedAsync() => CargarAsync();

    /// <summary>La petición de la pantalla: el día de hoy y todo lo que vence en los próximos 30 días.</summary>
    private static readonly ObtenerReclamacionRequisitosInboundQuery Peticion = new(Modo: ModoAvisosVencimientoInbound.Proximos30Dias);

    private async Task CargarAsync()
    {
        var solicitud = ++_solicitud;
        _cargando = true;
        _error = false;
        _participacionesSinValorar = 0;
        try
        {
            var datos = await Mediator.Send(Peticion);
            if (solicitud == _solicitud)
            {
                // Después de la consulta: si la carga cruza la medianoche, el día de la pantalla es el de la respuesta o el siguiente,
                // nunca uno anterior (un aviso que ya no vence en el futuro se dice «Vence hoy»).
                _hoy = DiaDeNegocio.Hoy();
                _error = datos is null;
                _empresas = datos is null ? [] : LogicaDocumentacionPendiente.Preparar(datos);
                _participacionesSinValorar = datos?.ParticipacionesSinValorar ?? 0;
            }
        }
        catch (Exception)
        {
            if (solicitud == _solicitud)
            {
                _empresas = [];
                _error = true;
            }
        }
        finally
        {
            if (solicitud == _solicitud)
                _cargando = false;
        }
    }

    private void QuitarFiltro() => _busqueda = string.Empty;

    /// <summary>El motivo visible de la banda: lo describe el botón «Reclamar» deshabilitado (aria-describedby).</summary>
    private const string IdAvisoSinEnvio = "dpe-aviso-sin-envio";

    /// <summary>La fila de detalle de una Empresa contratista: la controla su botón de desplegar (aria-controls).</summary>
    private static string IdDetalle(Guid empresaId) => $"dpe-detalle-{empresaId:N}";

    private void Alternar(Guid empresaId)
    {
        if (!_abiertas.Remove(empresaId))
            _abiertas.Add(empresaId);
    }

    private string TextoPendientes(ReclamacionEmpresaContratistaDto empresa)
    {
        var n = empresa.Pendientes.Count;
        var texto = n == 1 ? Textos["PendientesUno"].Value : Textos["PendientesVarios", n].Value;
        var enTolerancia = empresa.Pendientes.Count(p => p.EnTolerancia);
        return enTolerancia == 0 ? texto : $"{texto} · {Textos["PendientesEnTolerancia", enTolerancia].Value}";
    }

    // «2 en los próximos 30 días»: el rango que pide la pantalla; el detalle dice cuándo vence cada uno.
    private string TextoProximos(ReclamacionEmpresaContratistaDto empresa) =>
        Textos["ProximosEnRango", empresa.Avisos.Count].Value;

    // Un tipo que revela salud llega sin fecha (Chris, 2026-12-02, «Ocultarla en ambos»): solo se dice que vence dentro del rango.
    private string CuandoVence(AvisoVencimientoDto aviso)
    {
        if (aviso.Vencimiento is not { } vence)
            return Textos["VenceEnRango"].Value;
        var dias = vence.DayNumber - _hoy.DayNumber;
        var fecha = Textos["VenceEl", MascaraFecha.Formatear(vence)].Value;
        return dias switch
        {
            <= 0 => Textos["VenceHoy"].Value,
            1 => $"{fecha} · {Textos["EnUnDia"].Value}",
            _ => $"{fecha} · {Textos["EnDias", dias].Value}",
        };
    }

    private string Sujeto(SujetoDelRequisitoInbound sujeto, string? trabajador) =>
        sujeto == SujetoDelRequisitoInbound.EmpresaContratista
            ? Textos["SujetoEmpresa"].Value
            : Textos["SujetoTrabajador", string.IsNullOrWhiteSpace(trabajador) ? Textos["TrabajadorSinNombre"].Value : trabajador].Value;

    // Un tipo que revela salud llega sin causa ni vencimiento (art. 9 RGPD): sin causa y fuera de tolerancia no se inventa un motivo.
    private string? CausaDe(RequisitoPendienteDto pendiente)
    {
        var fecha = pendiente.Vencimiento is { } vence ? MascaraFecha.Formatear(vence) : null;
        if (pendiente.EnTolerancia && fecha is not null)
            return Textos["ToleranciaEl", fecha].Value;
        return pendiente.Causa switch
        {
            CausaNoAptitudInbound.Rechazado => Textos["EstadoRechazado"].Value,
            CausaNoAptitudInbound.PendienteDeSubir => Textos["EstadoPendienteDeSubir"].Value,
            CausaNoAptitudInbound.SinDocumentoValidado => Textos["CausaSinDocumento"].Value,
            CausaNoAptitudInbound.Vencido => fecha is null ? Textos["CausaVencido"].Value : Textos["CausaVencidoEl", fecha].Value,
            CausaNoAptitudInbound.SinFechaDeVencimiento => Textos["CausaSinFecha"].Value,
            _ => Textos["CausaSinAcreditar"].Value,
        };
    }
}
