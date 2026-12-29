using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.TrabajadoresContratistas;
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
    private enum EstadoTrabajador { PorConfirmar, SinAsignar, Confirmado, Rechazado }

    private sealed record CentroDeFila(Guid Id, string Nombre);

    /// <param name="Centros">Los de sus asignaciones por confirmar o confirmadas; una rechazada no asigna a ningún Centro.</param>
    private sealed record FilaTrabajador(TrabajadorContratistaDto Trabajador, string? Empresa,
        IReadOnlyList<CentroDeFila> Centros, EstadoTrabajador Estado)
    {
        public Guid TrabajadorId => Trabajador.TrabajadorId;
        public Guid EmpresaId => Trabajador.EmpresaContratistaId;
        public string Nombre { get; } = $"{Trabajador.Nombre} {Trabajador.Apellidos}";
        public string? Dni => Trabajador.Dni;
        public string? NombresDeCentros => Centros.Count == 0 ? null : string.Join(", ", Centros.Select(c => c.Nombre));
    }

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ResolutorContratosAcceso Resolutor { get; set; } = default!;

    [Inject] private DisponibilidadEscrituraTrabajadoresContratistas Disponibilidad { get; set; } = default!;

    private IReadOnlyList<FilaTrabajador> _filas = [];
    private IReadOnlyList<TrabajadorContratistaDto> _trabajadores = [];
    private IReadOnlyList<ContratoAccesoFila> _contratos = [];
    private bool _conEscritura;
    private bool _fichaVisible;
    private bool _guardandoFicha;
    private TrabajadorContratistaDto? _abierto;
    private bool _cargando = true;
    private bool _errorCarga;
    private bool _sinPermiso;
    private string _busqueda = string.Empty;
    private string _empresa = string.Empty;
    private string _centro = string.Empty;
    private string _puesto = string.Empty;
    private string? _estado;

    // Solo decide qué se ofrece: los comandos vuelven a comprobar el interruptor y la autoridad.
    private bool PuedeEscribir => _conEscritura && !_cargando && !_errorCarga && !_sinPermiso;

    private bool HayFiltrosActivos => !string.IsNullOrWhiteSpace(_busqueda) || _empresa.Length > 0 || _centro.Length > 0 || _puesto.Length > 0
        || !string.IsNullOrWhiteSpace(_estado);

    // Todos los filtros menos el estado: cada cifra de la franja dice cuántos quedarían al marcar solo ese estado.
    private IEnumerable<FilaTrabajador> SinFiltroDeEstado => _filas.Where(f =>
        (_empresa.Length == 0 || f.EmpresaId.ToString() == _empresa)
        && (_centro.Length == 0 || f.Centros.Any(c => c.Id.ToString() == _centro))
        && (_puesto.Length == 0 || f.Trabajador.Puesto == _puesto)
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

    private IReadOnlyList<OpcionEstado> OpcionesPuesto => _filas.Select(f => f.Trabajador.Puesto).OfType<string>().Distinct()
        .Order(StringComparer.CurrentCultureIgnoreCase).Select(p => new OpcionEstado(p, p)).ToList();

    // Sin la escritura no hay altas propias, así que nadie puede estar sin asignar.
    private IReadOnlyList<OpcionFranjaEstado> OpcionesEstado =>
        Enum.GetValues<EstadoTrabajador>().Where(e => _conEscritura || e != EstadoTrabajador.SinAsignar).Select(e => new OpcionFranjaEstado(TextoEstado(e), Tono(e), e.ToString())).ToList();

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
        _busqueda = _empresa = _centro = _puesto = string.Empty;
        _estado = null;
    }

    private void AbrirFicha(TrabajadorContratistaDto? trabajador)
    {
        if (!PuedeEscribir || _guardandoFicha || _fichaVisible)
            return;

        _abierto = trabajador;
        _fichaVisible = true;
    }

    private async Task CargarAsync()
    {
        _cargando = true;
        _errorCarga = _sinPermiso = false;
        try
        {
            _conEscritura = Disponibilidad.Disponible;
            var trabajadores = await Mediator.Send(new ObtenerTrabajadoresContratistasQuery());
            if (trabajadores is null)
            {
                _filas = [];
                _trabajadores = [];
                _contratos = [];
                _sinPermiso = true;
                return;
            }

            // Con la escritura, los contratos hacen falta aunque no haya Trabajadores: son los que ofrece el alta.
            _contratos = trabajadores.Count == 0 && !_conEscritura
                ? []
                : await Resolutor.ResolverAsync(await Mediator.Send(new ObtenerContratosAccesoQuery()));
            _trabajadores = trabajadores;
            var contratos = _contratos.ToDictionary(f => f.Contrato.Id);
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
            .Select(a => contratos.GetValueOrDefault(a.ContratoAccesoId)?.EmpresaNombre).FirstOrDefault(n => n is not null)
            // Un alta propia sin asignar no tiene asignaciones: el nombre sale de cualquier contrato con su Empresa contratista.
            ?? contratos.Values.FirstOrDefault(f => f.Contrato.EmpresaContratistaId == trabajador.EmpresaContratistaId && f.EmpresaNombre is not null)?.EmpresaNombre;
        var estado = asignado.Any(a => a.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar) ? EstadoTrabajador.PorConfirmar
            : asignado.Count > 0 ? EstadoTrabajador.Confirmado
            : trabajador.Asignaciones.Count == 0 ? EstadoTrabajador.SinAsignar
            : EstadoTrabajador.Rechazado;
        return new FilaTrabajador(trabajador, empresa, centros, estado);
    }
}
