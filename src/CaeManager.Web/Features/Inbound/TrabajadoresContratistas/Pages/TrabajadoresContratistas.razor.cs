using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.TrabajadoresContratistas.Queries.ObtenerTrabajadoresContratistas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using MediatR;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Inbound.TrabajadoresContratistas.Pages;

public partial class TrabajadoresContratistas
{
    // En orden de atención, como los demás listados: primero lo que pide una decisión.
    private enum EstadoTrabajador { PorConfirmar, Confirmado, Rechazado }

    private sealed record CentroDeFila(Guid Id, string Nombre);

    /// <param name="Centros">Los de sus asignaciones por confirmar o confirmadas; una rechazada no asigna a ningún Centro.</param>
    private sealed record FilaTrabajador(Guid TrabajadorId, Guid EmpresaId, string Nombre, string? Dni, string? Empresa,
        IReadOnlyList<CentroDeFila> Centros, EstadoTrabajador Estado)
    {
        public string? NombresDeCentros => Centros.Count == 0 ? null : string.Join(", ", Centros.Select(c => c.Nombre));
    }

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ResolutorContratosAcceso Resolutor { get; set; } = default!;

    private IReadOnlyList<FilaTrabajador> _filas = [];
    private bool _cargando = true;
    private bool _errorCarga;
    private bool _sinPermiso;
    private string _busqueda = string.Empty;
    private string _empresa = string.Empty;
    private string _centro = string.Empty;
    private string? _estado;

    private bool HayFiltrosActivos => !string.IsNullOrWhiteSpace(_busqueda) || _empresa.Length > 0 || _centro.Length > 0
        || !string.IsNullOrWhiteSpace(_estado);

    // Todos los filtros menos el estado: cada cifra de la franja dice cuántos quedarían al marcar solo ese estado.
    private IEnumerable<FilaTrabajador> SinFiltroDeEstado => _filas.Where(f =>
        (_empresa.Length == 0 || f.EmpresaId.ToString() == _empresa)
        && (_centro.Length == 0 || f.Centros.Any(c => c.Id.ToString() == _centro))
        && (string.IsNullOrWhiteSpace(_busqueda) || Contiene(f.Nombre) || Contiene(f.Dni)));

    private IReadOnlyList<FilaTrabajador> Visibles
    {
        get
        {
            var estados = SeleccionEstados.Separar(_estado);
            return SinFiltroDeEstado.Where(f => estados.Count == 0 || estados.Contains(f.Estado.ToString())).ToList();
        }
    }

    private IReadOnlyDictionary<string, int> Recuentos =>
        SinFiltroDeEstado.GroupBy(f => f.Estado.ToString()).ToDictionary(g => g.Key, g => g.Count());

    private IReadOnlyList<OpcionEstado> OpcionesEmpresa => _filas.Where(f => f.Empresa is not null)
        .DistinctBy(f => f.EmpresaId).OrderBy(f => f.Empresa, StringComparer.CurrentCultureIgnoreCase)
        .Select(f => new OpcionEstado(f.EmpresaId.ToString(), f.Empresa!)).ToList();

    private IReadOnlyList<OpcionEstado> OpcionesCentro => _filas.SelectMany(f => f.Centros)
        .DistinctBy(c => c.Id).OrderBy(c => c.Nombre, StringComparer.CurrentCultureIgnoreCase)
        .Select(c => new OpcionEstado(c.Id.ToString(), c.Nombre)).ToList();

    private IReadOnlyList<OpcionFranjaEstado> OpcionesEstado =>
        Enum.GetValues<EstadoTrabajador>().Select(e => new OpcionFranjaEstado(TextoEstado(e), Tono(e), e.ToString())).ToList();

    protected override Task OnInitializedAsync() => CargarAsync();

    private bool Contiene(string? texto) => texto?.Contains(_busqueda.Trim(), StringComparison.CurrentCultureIgnoreCase) == true;

    private static string TextoOpcion(IReadOnlyList<OpcionEstado> opciones, string valor) =>
        opciones.FirstOrDefault(o => o.Valor == valor)?.Texto ?? valor;

    private string TextoEstado(EstadoTrabajador estado) => Textos[$"Estado{estado}"].Value;

    private static TonoBadge Tono(EstadoTrabajador estado) => estado switch
    {
        EstadoTrabajador.PorConfirmar => TonoBadge.Advertencia,
        EstadoTrabajador.Confirmado => TonoBadge.Exito,
        _ => TonoBadge.Neutro,
    };

    private void LimpiarFiltros()
    {
        _busqueda = _empresa = _centro = string.Empty;
        _estado = null;
    }

    private async Task CargarAsync()
    {
        _cargando = true;
        _errorCarga = _sinPermiso = false;
        try
        {
            var trabajadores = await Mediator.Send(new ObtenerTrabajadoresContratistasQuery());
            if (trabajadores is null)
            {
                _filas = [];
                _sinPermiso = true;
                return;
            }

            var contratos = trabajadores.Count == 0
                ? []
                : (await Resolutor.ResolverAsync(await Mediator.Send(new ObtenerContratosAccesoQuery()))).ToDictionary(f => f.Contrato.Id);
            _filas = trabajadores.Select(t => Fila(t, contratos))
                .OrderBy(f => f.Estado).ThenBy(f => f.Nombre, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        catch (Exception)
        {
            _errorCarga = true;
        }
        finally
        {
            _cargando = false;
        }
    }

    private FilaTrabajador Fila(TrabajadorContratistaDto trabajador, Dictionary<Guid, ContratoAccesoFila> contratos)
    {
        var asignado = trabajador.Asignaciones.Where(a => a.Estado != EstadoAsignacionTrabajadorContrato.Rechazada).ToList();
        var centros = asignado.DistinctBy(a => a.CentroId)
            .Select(a => new CentroDeFila(a.CentroId,
                contratos.GetValueOrDefault(a.ContratoAccesoId)?.CentroNombre ?? Textos["CentroNoDisponible"].Value))
            .OrderBy(c => c.Nombre, StringComparer.CurrentCultureIgnoreCase).ToList();
        var empresa = trabajador.Asignaciones
            .Select(a => contratos.GetValueOrDefault(a.ContratoAccesoId)?.EmpresaNombre).FirstOrDefault(n => n is not null);
        var estado = asignado.Any(a => a.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar) ? EstadoTrabajador.PorConfirmar
            : asignado.Count > 0 ? EstadoTrabajador.Confirmado
            : EstadoTrabajador.Rechazado;
        return new FilaTrabajador(trabajador.TrabajadorId, trabajador.EmpresaContratistaId, $"{trabajador.Nombre} {trabajador.Apellidos}",
            trabajador.Dni, empresa, centros, estado);
    }
}
