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
/// documento y filtra por nombre. Los Trabajadores confirmados sin documentos validados en su contrato salen solo como recuento por contrato de
/// acceso (<see cref="ReclamacionRequisitosInboundDto.ComprobacionesPorReclamar"/>), sin nombre ni requisito. Lo que la Empresa contratista ya subió y espera veredicto no sale ni como pendiente ni como
/// próximo a vencer: la consulta lo quita con el índice de documentos por validar (IN-D7, Chris, 2026-11-30). Huecos declarados: sin contacto de reclamación legible ni historial de reclamaciones (Comunicaciones),
/// no hay envío, «Última reclamación», «Cuenta» ni CIF; el selector de Cliente empresarial de la maqueta falta: el DTO solo trae el Centro, no el Cliente empresarial de cada fila.
/// </summary>
public partial class DocumentacionPendiente
{
    [Inject] private IMediator Mediator { get; set; } = default!;

    private IReadOnlyList<EmpresaConDocumentacionPendiente> _empresas = [];
    private int _participacionesSinValorar;
    private readonly HashSet<Guid> _abiertas = [];
    private bool _cargando = true;
    private bool _error;
    private string _busqueda = string.Empty;
    private int _solicitud;
    private DateOnly _hoy;

    private bool HayDatos => !_cargando && !_error && _empresas.Count > 0;

    private IReadOnlyList<EmpresaConDocumentacionPendiente> Visibles =>
        [.. _empresas.Where(e => LogicaDocumentacionPendiente.Coincide(NombreEmpresa(e), _busqueda))];

    // Con varias sin razón social legible, un número las distingue en pantalla y en los nombres accesibles sin decir nada de ellas.
    private string NombreEmpresa(EmpresaConDocumentacionPendiente empresa)
    {
        if (empresa.EmpresaContratista is { } nombre)
            return nombre;
        var sinNombre = _empresas.Where(e => e.EmpresaContratista is null).ToList();
        return sinNombre.Count == 1 ? TextosContrato["EmpresaNoDisponible"].Value
            : $"{TextosContrato["EmpresaNoDisponible"].Value} ({sinNombre.IndexOf(empresa) + 1})";
    }

    // Los totales son los de todas las Empresas contratistas, no los del filtro: el filtro solo encuentra una fila.
    private int TotalPendientes => _empresas.Sum(e => e.Pendientes.Count);

    private int TotalSinDocumentos => _empresas.Sum(e => e.RequisitosSinDocumentos);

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

    /// <summary>La fila de detalle de una Empresa contratista: la controla su botón de desplegar (aria-controls).</summary>
    private static string IdDetalle(Guid empresaId) => $"dpe-detalle-{empresaId:N}";

    private void Alternar(Guid empresaId)
    {
        if (!_abiertas.Remove(empresaId))
            _abiertas.Add(empresaId);
    }

    private string TextoPendientes(EmpresaConDocumentacionPendiente empresa)
    {
        var n = empresa.Pendientes.Count;
        var texto = n == 1 ? Textos["PendientesUno"].Value : Textos["PendientesVarios", n].Value;
        var enTolerancia = empresa.Pendientes.Count(p => p.EnTolerancia);
        return enTolerancia == 0 ? texto : $"{texto} · {Textos["PendientesEnTolerancia", enTolerancia].Value}";
    }

    private string TextoSinDocumentos(EmpresaConDocumentacionPendiente empresa) =>
        empresa.RequisitosSinDocumentos is 1 ? Textos["SinDocumentosUno"].Value : Textos["SinDocumentosVarios", empresa.RequisitosSinDocumentos].Value;

    private string DetalleSinDocumentos(ComprobacionDocumentalInboundDto contrato)
    {
        var texto = Textos["SinDocumentosContrato", contrato.TrabajadoresSinEvidencia, contrato.RequisitosPorComprobar].Value;
        return contrato.RequisitosEnValidacion == 0
            ? texto : $"{texto} · {Textos["SinDocumentosPorValidar", contrato.RequisitosEnValidacion].Value}";
    }

    // «2 en los próximos 30 días»: el rango que pide la pantalla; el detalle dice cuándo vence cada uno.
    private string TextoProximos(EmpresaConDocumentacionPendiente empresa) =>
        Textos["ProximosEnRango", empresa.Avisos.Count].Value;

    // Rótulo corto y, debajo, la fecha que el rótulo no dice. Un tipo que revela salud llega sin fecha (Chris, 2026-12-02,
    // «Ocultarla en ambos»): solo se dice que vence dentro del rango.
    private (string Texto, string? Motivo) CuandoVence(AvisoVencimientoDto aviso)
    {
        if (aviso.Vencimiento is not { } vence)
            return (Textos["VenceEnRango"].Value, null);
        var dias = vence.DayNumber - _hoy.DayNumber;
        var fecha = MascaraFecha.Formatear(vence);
        return dias switch
        {
            <= 0 => (Textos["VenceHoy"].Value, null),
            1 => (Textos["VenceManana"].Value, fecha),
            _ => (Textos["VenceEnDias", dias].Value, fecha),
        };
    }

    private string Sujeto(SujetoDelRequisitoInbound sujeto, string? trabajador) =>
        sujeto == SujetoDelRequisitoInbound.EmpresaContratista
            ? Textos["SujetoEmpresa"].Value
            : Textos["SujetoTrabajador", string.IsNullOrWhiteSpace(trabajador) ? Textos["TrabajadorSinNombre"].Value : trabajador].Value;

    // Un tipo que revela salud llega sin causa ni vencimiento (art. 9 RGPD): «Sin acreditar», sin motivo debajo. En
    // tolerancia la fecha que llega es la del vencimiento, no la del fin de la tolerancia: se dice como vencimiento.
    private (string Texto, string? Motivo) CausaDe(RequisitoPendienteDto pendiente)
    {
        var fecha = pendiente.Vencimiento is { } vence ? MascaraFecha.Formatear(vence) : null;
        if (pendiente.EnTolerancia && fecha is not null)
            return (Textos["EnTolerancia"].Value, Textos["CausaVencidoEl", fecha].Value);
        return pendiente.Causa switch
        {
            CausaNoAptitudInbound.Rechazado => (Textos["CausaRechazado"].Value, Textos["CausaRechazadoMotivo"].Value),
            CausaNoAptitudInbound.PendienteDeSubir => (Textos["EstadoPendienteDeSubir"].Value, null),
            CausaNoAptitudInbound.SinDocumentoValidado => (Textos["CausaSinDocumento"].Value, null),
            CausaNoAptitudInbound.Vencido => (Textos["CausaVencido"].Value, fecha),
            CausaNoAptitudInbound.SinFechaDeVencimiento => (Textos["CausaSinFecha"].Value, null),
            _ => (Textos["CausaSinAcreditar"].Value, null),
        };
    }
}
