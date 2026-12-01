using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Web.Components.DesignSystem;
using MediatR;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Inbound.Reclamacion.Pages;

/// <summary>
/// «Documentación pendiente»: una fila por Empresa contratista con lo que le falta (<see cref="ReclamacionEmpresaContratistaDto.Pendientes"/>)
/// y lo que vence a 30, 15 y 7 días (<see cref="ReclamacionEmpresaContratistaDto.Avisos"/>). La pantalla no calcula nada: la autoridad
/// es la de <see cref="ObtenerReclamacionRequisitosInboundQuery"/> (ValidarInbound y Asignación de Cartera), y solo agrupa por
/// documento y filtra por nombre. Huecos declarados: sin contacto de reclamación legible ni historial de reclamaciones (Comunicaciones),
/// no hay envío, «Última reclamación», «Cuenta» ni CIF; el selector de Cliente empresarial de la maqueta falta: el DTO solo trae el Centro, no el Cliente empresarial de cada fila.
/// </summary>
public partial class DocumentacionPendiente
{
    [Inject] private IMediator Mediator { get; set; } = default!;

    private IReadOnlyList<ReclamacionEmpresaContratistaDto> _empresas = [];
    private readonly HashSet<Guid> _abiertas = [];
    private bool _cargando = true;
    private bool _error;
    private string _busqueda = string.Empty;
    private int _solicitud;

    private bool HayDatos => !_cargando && !_error && _empresas.Count > 0;

    private bool HayFiltro => !string.IsNullOrWhiteSpace(_busqueda);

    private IReadOnlyList<ReclamacionEmpresaContratistaDto> Visibles =>
        [.. _empresas.Where(e => LogicaDocumentacionPendiente.Coincide(e.EmpresaContratista, _busqueda))];

    // Los totales son los de todas las Empresas contratistas, no los del filtro: el filtro solo encuentra una fila.
    private int TotalPendientes => _empresas.Sum(e => e.Pendientes.Count);

    private int TotalProximos => _empresas.Sum(e => e.Avisos.Count);

    protected override Task OnInitializedAsync() => CargarAsync();

    private async Task CargarAsync()
    {
        var solicitud = ++_solicitud;
        _cargando = true;
        _error = false;
        try
        {
            var datos = await Mediator.Send(new ObtenerReclamacionRequisitosInboundQuery());
            if (solicitud == _solicitud)
                _empresas = LogicaDocumentacionPendiente.Preparar(datos);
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

    // «2 en 7 días · 1 en 30 días»: de la ola más cercana a la más lejana.
    private string TextoProximos(ReclamacionEmpresaContratistaDto empresa) =>
        string.Join(" · ", empresa.Avisos.GroupBy(a => (int)a.Ola).OrderBy(g => g.Key)
            .Select(g => Textos["ProximosOla", g.Count(), g.Key].Value));

    private string Sujeto(SujetoDelRequisitoInbound sujeto, string? trabajador) =>
        sujeto == SujetoDelRequisitoInbound.EmpresaContratista
            ? Textos["SujetoEmpresa"].Value
            : Textos["SujetoTrabajador", string.IsNullOrWhiteSpace(trabajador) ? Textos["TrabajadorSinNombre"].Value : trabajador].Value;

    // Un tipo que revela salud llega sin causa ni vencimiento (art. 9 RGPD): sin causa y fuera de tolerancia no se inventa un motivo.
    private string? CausaDe(RequisitoPendienteDto pendiente)
    {
        var fecha = pendiente.Vencimiento is { } vence ? MascaraFecha.Formatear(vence) : null;
        if (pendiente.EnTolerancia)
            return Textos["ToleranciaEl", fecha ?? string.Empty].Value;
        return pendiente.Causa switch
        {
            CausaNoAptitudInbound.SinDocumentoValidado => Textos["CausaSinDocumento"].Value,
            CausaNoAptitudInbound.Vencido => fecha is null ? Textos["CausaVencido"].Value : Textos["CausaVencidoEl", fecha].Value,
            CausaNoAptitudInbound.SinFechaDeVencimiento => Textos["CausaSinFecha"].Value,
            _ => Textos["CausaSinAcreditar"].Value,
        };
    }
}
