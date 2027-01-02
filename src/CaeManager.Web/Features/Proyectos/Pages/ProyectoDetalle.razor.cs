using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Proyectos.Commands.ActualizarProyecto;
using CaeManager.Application.Proyectos.Commands.AsignarTecnicoProyecto;
using CaeManager.Application.Proyectos.Commands.CerrarProyecto;
using CaeManager.Application.Proyectos.Commands.DesasignarTecnicoProyecto;
using CaeManager.Application.Proyectos.Commands.EliminarProyecto;
using CaeManager.Application.Proyectos.Commands.ReabrirProyecto;
using CaeManager.Application.Proyectos.Commands.RestaurarProyecto;
using CaeManager.Application.Proyectos.Queries.ObtenerProyectoPorId;
using CaeManager.Application.Proyectos.Queries.ObtenerTecnicosProyecto;
using CaeManager.Application.Proyectos.Queries.ObtenerEmpresasProyecto;
using CaeManager.Application.Proyectos.Queries.ObtenerVehiculosProyecto;
using CaeManager.Application.Proyectos.Queries.ObtenerVisitasProyecto;
using CaeManager.Application.Trabajadores.Queries.ObtenerDocumentacionPorCentroDeTrabajador;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Common;
using CaeManager.Web.Components;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Documentos;
using CaeManager.Web.Components.Workspace;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Proyectos.Pages;

/// <summary>
/// Proyecto 360: conserva los comandos del panel y añade lecturas autorizadas de Empresas empleadoras,
/// Vehículos, Visitas del periodo e Historial a las consultas del panel de detalle del listado de Proyectos
/// (<see cref="Proyectos"/>). Empresas deriva sus participantes de los técnicos activos y mide
/// los documentos que exige el Centro. Vehículos son los de esas mismas Empresas participantes (un Vehículo
/// no se asigna a un Proyecto en el modelo). Visitas deriva el mismo Centro y el periodo del Proyecto.
/// Historial es la auditoría genérica del propio Proyecto (<c>PestanaHistorial</c>, como Centro y Empresa 360):
/// no incluye altas ni bajas de técnicos porque no tienen EntidadId de Proyecto. No hay porcentaje global del
/// Proyecto (decisión del propietario, 2026-10-16): solo el porcentaje de cada Empresa dentro de él, pendiente.
/// Tampoco hay en el modelo figuras del Proyecto, adhesión al plan de seguridad ni historial de envíos.
///
/// <para>
/// Lo que el panel enseñaba como campo y aquí cambia de sitio: el estado va en la pastilla
/// de la cabecera, los recuentos en las pestañas y «Días abiertos» en la tarjeta Plazo.
/// Todas las pestañas muestran el total; Técnicos y Empresas lo marcan con «!» en rojo si hay estados rojos.
/// </para>
///
/// <para>
/// Editar y asignar técnico son formularios laterales (<c>DrawerFormulario</c>), que traen
/// su propio aviso de cambios sin guardar; mientras uno está abierto no se puede pulsar
/// cerrar, reabrir ni eliminar, así que esas acciones no necesitan preguntar por lo que
/// haya a medias, como hacía el panel.
/// </para>
/// </summary>
public partial class ProyectoDetalle : CaeManager.Web.Components.PaginaInteractiva, IDisposable
{
    internal const string PestanaTecnicos = "tecnicos";
    internal const string PestanaDocumentos = "documentos";
    internal const string PestanaFicha = "ficha";
    internal const string PestanaEmpresas = "empresas";
    internal const string PestanaVisitas = "visitas";
    internal const string PestanaVehiculos = "vehiculos";
    internal const string PestanaHistorial = "historial";

    [Parameter] public Guid ProyectoId { get; set; }

    /// <summary>Pestaña activa, en la URL (sin parámetro = Técnicos), como en Empresa 360.</summary>
    [Parameter, SupplyParameterFromQuery(Name = "pestana")] public string? Pestana { get; set; }

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ILogger<ProyectoDetalle> Logger { get; set; } = default!;
    [Inject] private ContextWorkspaceService WorkspaceService { get; set; } = default!;
    [Inject] private NavigationManager NavigationManager { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;

    private ProyectoDetalleDto? _detalle;
    private bool _cargando = true;
    private bool _error;
    /// <summary>
    /// La consulta devolvió null: la ficha no está en el Tenant activo (o no existe; es el mismo estado, § 4.5).
    /// No es un fallo transitorio, así que no lleva «Reintentar»: lo pinta <c>FichaNoEncontrada</c>.
    /// </summary>
    private bool _noEncontrada;

    private List<TecnicoProyectoDto> _tecnicos = [];
    private IReadOnlyList<EmpresaProyectoDto> _empresasProyecto = [];
    private IReadOnlyList<VisitaProyectoDto> _visitasProyecto = [];
    private IReadOnlyList<VehiculoProyectoDto> _vehiculosProyecto = [];
    private bool _cargandoRelacionados = true;
    private bool _errorEmpresasProyecto;
    private bool _errorVisitasProyecto;
    private bool _errorVehiculosProyecto;
    private int _cargaRelacionados;

    private bool _cargandoTecnicos = true;
    private bool _errorTecnicos;

    /// <summary>
    /// Proyecto que esta instancia tiene cargado: Blazor reutiliza la instancia al pasar de
    /// un proyecto a otro, y sin esto cada cambio de pestaña en la URL relanzaría la carga.
    /// </summary>
    private Guid? _proyectoCargado;

    /// <summary>
    /// Un contador por carga (patrón de Empresa 360): cada respuesta compara el suyo antes
    /// de escribir y, si ya no es el vigente, se descarta. Es el equivalente en una página
    /// con ruta propia de la guarda <c>_versionDetalle</c> del panel: la respuesta tardía de
    /// otro proyecto no se pinta en este.
    /// </summary>
    private int _cargaDetalle;
    private int _cargaTecnicos;

    private readonly CancellationTokenSource _ciclo = new();
    private CancellationToken _cancelacion;
    private bool _desechado;

    private static DateOnly Hoy => DiaDeNegocio.Hoy();

    private string PestanaActiva => Pestana is PestanaDocumentos or PestanaFicha or PestanaEmpresas or PestanaVisitas or PestanaVehiculos or PestanaHistorial ? Pestana : PestanaTecnicos;

    private IReadOnlyList<BreadcrumbElemento> Miguero =>
        [new BreadcrumbElemento(Textos["MigaProyectos"]), new BreadcrumbElemento(_detalle?.Nombre ?? "…")];

    private IReadOnlyList<PestanaDefinicion> Pestanas =>
    [
        new(PestanaTecnicos, Textos["PestanaTecnicos"])
        {
            Contador = _detalle is null ? null
                : new ContadorPestana(TecnicosActivosAhora, Textos["GlosaTecnicosActivos"], EnAlerta: TecnicosEnAlerta > 0)
        },
        new(PestanaEmpresas, Textos["PestanaEmpresasProyecto"])
        {
            Contador = _cargandoRelacionados || _errorEmpresasProyecto ? null
                : new ContadorPestana(_empresasProyecto.Count, Textos["PestanaEmpresasProyecto"], EnAlerta: EmpresasEnAlerta > 0)
        },
        new(PestanaVehiculos, Textos["PestanaVehiculosProyecto"])
        {
            Contador = _cargandoRelacionados || _errorVehiculosProyecto ? null
                : new ContadorPestana(_vehiculosProyecto.Count, Textos["PestanaVehiculosProyecto"])
        },
        new(PestanaDocumentos, Textos["PestanaDocumentos"])
        {
            Contador = _detalle is null ? null : new ContadorPestana(_detalle.DocumentosGestionados, Textos["GlosaDocumentosGestionados"])
        },
        new(PestanaVisitas, Textos["PestanaVisitasProyecto"])
        {
            Contador = _cargandoRelacionados || _errorVisitasProyecto ? null
                : new ContadorPestana(_visitasProyecto.Count, Textos["PestanaVisitasProyecto"])
        },
        // «Historial» va la última y «Ficha» justo antes, como en Centro 360.
        new(PestanaFicha, Comunes["PestanaFicha"]),
        new(PestanaHistorial, Textos["PestanaHistorialProyecto"])
    ];

    /// <summary>
    /// Con la lista de técnicos ya cargada se cuenta sobre ella, para que el contador de la
    /// pestaña siga a un alta o a una baja sin volver a pedir el detalle.
    /// </summary>
    private int TecnicosActivosAhora =>
        _cargandoTecnicos || _errorTecnicos ? _detalle?.TecnicosActivos ?? 0 : _tecnicos.Count(t => t.EstaActivo);

    private int TecnicosEnAlerta => _cargandoTecnicos || _errorTecnicos ? 0
        : _tecnicos.Count(t => TonoDelTecnico(t) == TonoFila.Peligro);

    private int EmpresasEnAlerta => _empresasProyecto.Count(e => TonoDeEstadoDocumental(e.EstadoDocumental) == TonoFila.Peligro);

    /// <summary>
    /// Con el proyecto cerrado las listas quedan en solo lectura, como dibuja el mockup: la
    /// acción principal pasa a ser «Reabrir» y no se asignan ni se dan de baja técnicos.
    /// </summary>
    private bool ListasEditables => _detalle is { EstaAbierto: true };

    /// <summary>
    /// Lo que cada técnico activo tiene en el Centro del Proyecto: su fracción con los requisitos del Centro y su peor
    /// estado, o <c>null</c> si no está asignado a ese Centro. Sin clave, la lectura falló y la fila queda sin estado.
    /// </summary>
    private Dictionary<Guid, CentroDocumentacionTrabajadorDto?> _estadoEnCentro = [];

    /// <summary>Del peor estado al mejor, como dibuja el mockup: «Sin asignar al Centro» va entre En tolerancia y Por vencer.</summary>
    private int SeveridadDelTecnico(TecnicoProyectoDto tecnico) =>
        !_estadoEnCentro.TryGetValue(tecnico.TrabajadorId, out var centro) ? int.MaxValue
        : centro is null ? SeveridadEstadoDocumento.Rango(EstadoDocumento.EnTolerancia) * 10 + 5
        : SeveridadEstadoDocumento.Rango(centro.PeorEstado) * 10;

    private IEnumerable<TecnicoProyectoDto> TecnicosActivos =>
        _tecnicos.Where(t => t.EstaActivo).OrderBy(SeveridadDelTecnico);

    private CentroDocumentacionTrabajadorDto? EstadoEnCentroDe(TecnicoProyectoDto tecnico) =>
        _estadoEnCentro.GetValueOrDefault(tecnico.TrabajadorId);

    private bool SinAsignarAlCentro(TecnicoProyectoDto tecnico) =>
        tecnico.EstaActivo && _estadoEnCentro.TryGetValue(tecnico.TrabajadorId, out var centro) && centro is null;

    /// <summary>Tinte de la fila de una Empresa, un Vehículo o un técnico según el peor estado de sus documentos.</summary>
    private static TonoFila? TonoDeEstadoDocumental(EstadoDocumento? estado) => estado switch
    {
        EstadoDocumento.Faltante or EstadoDocumento.Vencido => TonoFila.Peligro,
        EstadoDocumento.EnTolerancia or EstadoDocumento.EnToleranciaMensual or EstadoDocumento.Urgente or EstadoDocumento.Proximo or EstadoDocumento.SinConfirmar => TonoFila.Advertencia,
        _ => null,
    };

    private static int SeveridadDocumental(EstadoDocumento? estado) =>
        estado is { } conocido ? SeveridadEstadoDocumento.Rango(conocido) : int.MaxValue;

    /// <summary>« · motivo» (el documento que causa el estado) para cerrar la línea de detalle; vacío si no hay incidencias.</summary>
    private static string MotivoDocumental(IReadOnlyList<IncidenciaDocumentalDto> incidencias) =>
        MotivoIncidenciasUi.Texto(incidencias, CaeManager.Domain.Common.DiaDeNegocio.Hoy()) is { } motivo
            ? " · " + motivo
            : string.Empty;

    private TonoFila? TonoDelTecnico(TecnicoProyectoDto tecnico)
    {
        if (!tecnico.EstaActivo) return null;
        if (SinAsignarAlCentro(tecnico)) return TonoFila.Advertencia;
        return TonoDeEstadoDocumental(EstadoEnCentroDe(tecnico)?.PeorEstado);
    }

    /// <summary>
    /// Lee juntos los técnicos activos después de pintar la lista. Si falla el lote, aísla el fallo
    /// para que solo las filas sin dato conserven «Activo».
    /// </summary>
    private async Task CargarEstadoEnCentroAsync(int carga, Guid proyectoId, IReadOnlyList<TecnicoProyectoDto> tecnicos)
    {
        if (_detalle is null) return;
        var centroId = _detalle.CentroId;
        var activos = tecnicos.Where(t => t.EstaActivo).Select(t => t.TrabajadorId).Distinct().ToArray();
        if (activos.Length == 0 || !Vigente()) return;

        try
        {
            var filas = await Mediator.Send(new ObtenerDocumentacionPorCentroDeTrabajadorQuery(activos[0])
            {
                CentroId = centroId,
                TrabajadorIdsAdicionales = activos[1..]
            }, _cancelacion);
            if (!Vigente()) return;
            var porTrabajador = filas.Where(f => f.CentroId == centroId).ToLookup(f => f.TrabajadorId);
            foreach (var id in activos)
                _estadoEnCentro[id] = porTrabajador[id].FirstOrDefault();
            StateHasChanged();
        }
        catch (OperationCanceledException) when (_cancelacion.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (activos.Length == 1 || !Vigente()) return;
            Logger.LogWarning("Falló la consulta por lote de documentación en Proyecto 360. Se reintenta por Trabajador. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
            foreach (var id in activos)
            {
                if (!Vigente()) return;
                try
                {
                    var filas = await Mediator.Send(new ObtenerDocumentacionPorCentroDeTrabajadorQuery(id) { CentroId = centroId }, _cancelacion);
                    if (!Vigente()) return;
                    _estadoEnCentro[id] = filas.FirstOrDefault(c => c.CentroId == centroId);
                    StateHasChanged();
                }
                catch (OperationCanceledException) when (_cancelacion.IsCancellationRequested) { return; }
                catch (Exception) { /* La fila conserva «Activo». */ }
            }
        }

        bool Vigente() => !_cancelacion.IsCancellationRequested && carga == _cargaTecnicos && ProyectoId == proyectoId;
    }

    private IReadOnlyList<TecnicoProyectoDto> TecnicosDeBaja => _tecnicos.Where(t => !t.EstaActivo).ToList();

    protected override void OnInitialized() => _cancelacion = _ciclo.Token;

    /// <summary>Solo recarga cuando cambia el proyecto: la pestaña también llega por aquí (viaja en la URL).</summary>
    protected override async Task OnParametersSetAsync()
    {
        if (_proyectoCargado == ProyectoId)
            return;

        _proyectoCargado = ProyectoId;
        ReiniciarParaNuevoProyecto();
        await CargarAsync();
    }

    /// <summary>Nada del proyecto anterior sobrevive al cambio, tampoco un formulario abierto.</summary>
    private void ReiniciarParaNuevoProyecto()
    {
        _cargaDetalle++;
        _cargaTecnicos++;
        _cargaRelacionados++;
        _empresasProyecto = [];
        _visitasProyecto = [];
        _vehiculosProyecto = [];
        _cargandoRelacionados = true;
        _errorEmpresasProyecto = false;
        _errorVisitasProyecto = false;
        _errorVehiculosProyecto = false;
        _detalle = null;
        _error = false;
        _tecnicos = [];
        _estadoEnCentro = [];
        _cargandoTecnicos = true;
        _errorTecnicos = false;
        _editarVisible = false;
        _asignarVisible = false;
        _cerrarVisible = false;
        _confirmarReabrirVisible = false;
        _confirmarEliminarVisible = false;
        _tecnicoADarDeBaja = null;
        ReiniciarRequisitosEvento();
    }

    private async Task CargarAsync()
    {
        var carga = ++_cargaDetalle;
        var proyectoId = ProyectoId;
        _cargando = true;
        _error = false;
        // Desmonta FichaNoEncontrada de un Id anterior: «Atrás»/«Adelante» reutilizan la página.
        _noEncontrada = false;

        try
        {
            // Inexistente o fuera de alcance, ObtenerProyectoPorIdQuery devuelve null,
            // y la página no distingue un caso del otro, igual que el panel.
            var detalle = await Mediator.Send(new ObtenerProyectoPorIdQuery(proyectoId), _cancelacion);
            if (carga != _cargaDetalle) return;
            _detalle = detalle;
            _noEncontrada = detalle is null;
        }
        catch (OperationCanceledException) when (_cancelacion.IsCancellationRequested)
        {
            return;
        }
        catch (Exception)
        {
            if (carga == _cargaDetalle)
            {
                _detalle = null;
                _noEncontrada = false;
                _error = true;
            }
        }
        finally
        {
            if (carga == _cargaDetalle)
                _cargando = false;
        }

        if (carga == _cargaDetalle && _detalle is not null)
        {
            // Los requisitos, antes: la carga de los técnicos hace una consulta por participante.
            await CargarRequisitosEventoAsync();
            if (carga == _cargaDetalle)
                await CargarTecnicosAsync();
        }
    }

    private async Task CargarTecnicosAsync()
    {
        var carga = ++_cargaTecnicos;
        var proyectoId = ProyectoId;
        _cargandoTecnicos = true;
        _errorTecnicos = false;

        try
        {
            var tecnicos = await Mediator.Send(new ObtenerTecnicosProyectoQuery(proyectoId), _cancelacion);
            if (carga != _cargaTecnicos) return;
            _tecnicos = tecnicos.ToList();
            _estadoEnCentro = [];
        }
        catch (OperationCanceledException) when (_cancelacion.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (carga == _cargaTecnicos)
                _errorTecnicos = true;
        }
        finally
        {
            if (carga == _cargaTecnicos)
                _cargandoTecnicos = false;
        }
        if (carga == _cargaTecnicos && _detalle is not null && _detalle.Id == proyectoId)
        {
            await CargarRelacionadosAsync();
            await CargarEstadoEnCentroAsync(carga, proyectoId, _tecnicos);
        }
    }

    private async Task CargarRelacionadosAsync()
    {
        var carga = ++_cargaRelacionados;
        var proyectoId = ProyectoId;
        _cargandoRelacionados = true;
        _errorEmpresasProyecto = false;
        _errorVisitasProyecto = false;
        _errorVehiculosProyecto = false;
        // Secuenciales: los lectores comparten el DbContext del scope.
        try
        {
            var empresas = await Mediator.Send(new ObtenerEmpresasProyectoQuery(proyectoId), _cancelacion);
            if (carga != _cargaRelacionados) return;
            _empresasProyecto = empresas;
        }
        catch (OperationCanceledException) when (_cancelacion.IsCancellationRequested) { return; }
        catch (Exception) { if (carga == _cargaRelacionados) _errorEmpresasProyecto = true; }
        try
        {
            var visitas = await Mediator.Send(new ObtenerVisitasProyectoQuery(proyectoId), _cancelacion);
            if (carga != _cargaRelacionados) return;
            _visitasProyecto = visitas;
        }
        catch (OperationCanceledException) when (_cancelacion.IsCancellationRequested) { return; }
        catch (Exception) { if (carga == _cargaRelacionados) _errorVisitasProyecto = true; }
        try
        {
            var vehiculos = await Mediator.Send(new ObtenerVehiculosProyectoQuery(proyectoId), _cancelacion);
            if (carga != _cargaRelacionados) return;
            _vehiculosProyecto = vehiculos;
        }
        catch (OperationCanceledException) when (_cancelacion.IsCancellationRequested) { return; }
        catch (Exception) { if (carga == _cargaRelacionados) _errorVehiculosProyecto = true; }
        finally { if (carga == _cargaRelacionados) _cargandoRelacionados = false; }
    }

    private Task AbrirEmpresaProyectoAsync(EmpresaProyectoDto empresa) => WorkspaceService.AbrirAsync(
        empresa.DesdeEmpresaDirecta ? EntidadWorkspace.Empresa : EntidadWorkspace.Subcontrata,
        empresa.Id, empresa.RazonSocial, "informacion");

    private string RutaEmpresaProyecto(EmpresaProyectoDto empresa) =>
        $"/{(empresa.DesdeEmpresaDirecta ? "empresas" : "subcontratas")}/{empresa.Id}";

    private string TextoPapelEmpresaProyecto(EmpresaProyectoDto empresa) =>
        Textos[empresa.DesdeEmpresaDirecta && empresa.DesdeRelacionSubcontrata ? "EmpresaProyectoAmbosPapeles"
            : empresa.DesdeEmpresaDirecta ? "EmpresaProyectoPapelDirecta" : "EmpresaProyectoPapelSubcontrata"];

    private Task AbrirVehiculoProyectoAsync(VehiculoProyectoDto vehiculo) =>
        WorkspaceService.AbrirAsync(EntidadWorkspace.Vehiculo, vehiculo.Id, vehiculo.Nombre, "informacion");

    private void IrAVehiculoProyecto(Guid vehiculoId) => NavigationManager.NavigateTo($"/vehiculos/{vehiculoId}");

    private void IrAVisitaProyecto(Guid visitaId) => NavigationManager.NavigateTo($"/visitas/{visitaId}");

    private void ProgramarVisitaProyecto()
    {
        if (_detalle?.EstaAbierto == true)
            NavigationManager.NavigateTo($"/visitas?centroId={_detalle.CentroId}");
    }

    private void IrABreadcrumb(int indice)
    {
        if (indice == 0)
            NavigationManager.NavigateTo("/proyectos");
    }

    private void CambiarPestana(string pestana) =>
        NavigationManager.ActualizarFiltroEnUrl("pestana", pestana == PestanaTecnicos ? null : pestana, estadoHistorial: null);

    private Task AbrirPanelTrabajador(TecnicoProyectoDto tecnico) =>
        WorkspaceService.AbrirAsync(EntidadWorkspace.Trabajador, tecnico.TrabajadorId, tecnico.TrabajadorNombreCompleto, "informacion");

    private void IrAFichaTrabajador(TecnicoProyectoDto tecnico) =>
        NavigationManager.NavigateTo($"/trabajadores/{tecnico.TrabajadorId}");

    /// <summary>
    /// D-4 (#2005): una baja que hizo el Sistema al cerrar el evento dice que fue por el fin del evento, y la que acompañó
    /// a un cierre a mano, que fue por el cierre del proyecto; una desasignación a mano, o una baja anterior a que constara
    /// el motivo, solo da la fecha. Compartida con el panel de técnicos de <c>Proyectos</c> para que las dos pantallas lo
    /// cuenten igual.
    /// </summary>
    internal static string ClaveMetaBaja(Domain.Proyectos.MotivoBajaProyectoTecnico? motivo) =>
        motivo switch
        {
            Domain.Proyectos.MotivoBajaProyectoTecnico.FinDelEvento => "MetaBajaFinDelEvento",
            Domain.Proyectos.MotivoBajaProyectoTecnico.CierreDelProyecto => "MetaBajaCierreDelProyecto",
            _ => "MetaBajaFecha"
        };

    private string MetaTecnico(TecnicoProyectoDto tecnico)
    {
        var partes = new List<string> { Textos["MetaAltaFecha", tecnico.FechaAlta] };
        if (tecnico.FechaBaja is { } baja)
            partes.Add(Textos[ClaveMetaBaja(tecnico.MotivoBaja), baja]);
        if (SinAsignarAlCentro(tecnico) && _detalle is not null)
            partes.Add(Textos["MetaTecnicoSinAsignar", _detalle.CentroNombre]);
        return string.Join(" · ", partes);
    }

    private string Plural(int cantidad, string claveUno, string claveVarios) =>
        Textos[cantidad == 1 ? claveUno : claveVarios, cantidad];

    // ---- Plazo ----

    private int? PorcentajeDelPlazo => _detalle is null
        ? null
        : PlazoProyecto.PorcentajeDelPlazo(_detalle.FechaInicio, _detalle.FechaFinPrevista, _detalle.FechaCierreReal, Hoy);

    private string PlazoTitulo => _detalle is null
        ? string.Empty
        : PlazoProyecto.DiasAbiertos(_detalle.Tipo, _detalle.FechaInicio, _detalle.FechaFinPrevista, _detalle.FechaCierreReal, Hoy) is { } dias
            ? Plural(dias, "PlazoDiasAbiertoUno", "PlazoDiasAbiertoVarios")
            : Textos["PlazoSinEmpezar"];

    private string PlazoDetalle
    {
        get
        {
            if (_detalle is null)
                return string.Empty;

            var fin = _detalle.FechaFinPrevista;

            // Un evento pasado de su fin ya está cerrado aunque el proceso programado aún no lo haya persistido.
            if (PlazoProyecto.CierreEfectivo(_detalle.Tipo, fin, _detalle.FechaCierreReal, Hoy) is { } cierre)
            {
                var cerrado = Textos["PlazoCerradoEl", cierre].Value;
                if (fin is not { } previsto || previsto == cierre)
                    return cerrado;

                var margen = previsto.DayNumber - cierre.DayNumber;
                return margen > 0
                    ? $"{cerrado} · {Plural(margen, "PlazoAntesDelFinUno", "PlazoAntesDelFinVarios")}"
                    : $"{cerrado} · {Plural(-margen, "PlazoDespuesDelFinUno", "PlazoDespuesDelFinVarios")}";
            }

            if (fin is not { } finPrevisto || PorcentajeDelPlazo is not { } porcentaje)
                return fin is null ? Textos["PlazoSinFinPrevisto"] : string.Empty;

            var quedan = finPrevisto.DayNumber - Hoy.DayNumber;
            return quedan >= 0
                ? $"{Textos["PlazoPorcentaje", porcentaje]} · {Plural(quedan, "PlazoQuedanUno", "PlazoQuedanVarios")}"
                : $"{Textos["PlazoPorcentaje", porcentaje]} · {Plural(-quedan, "PlazoSuperadoUno", "PlazoSuperadoVarios")}";
        }
    }

    // ---- Editar proyecto ----

    private bool _editarVisible;
    private bool _guardandoEdicion;
    private string _editNombre = string.Empty;
    private string _editFechaFinPrevista = string.Empty;

    /// <summary>El fin previsto tiene un texto que no es una fecha entera (entrega «»): Guardar no borra el fin previsto guardado.</summary>
    private bool _editFechaFinPrevistaNoValida;
    private string _editNotas = string.Empty;

    // Al volver a ser una fecha entera (o quedar vacía), el aviso «no es una fecha» de un envío anterior ya no es cierto.
    private void AlCambiarEditFechaFinPrevistaNoValida(bool noValida)
    {
        _editFechaFinPrevistaNoValida = noValida;
        if (!noValida && _editError == Comunes["CampoFechaCorregirAntes"])
            _editError = null;
    }
    private Dictionary<string, string> _editErrores = new();
    private string? _editError;
    private readonly InstantaneaFormulario _instantaneaEdicion = new();

    // Una fecha a medias no cambia el valor del formulario («»), pero es texto que se pierde al cerrar.
    private bool HayCambiosEnEdicion =>
        _editarVisible
        && (_instantaneaEdicion.Difiere(_editNombre, _editFechaFinPrevista, _editNotas) || _editFechaFinPrevistaNoValida);

    private void AbrirEditar()
    {
        if (_detalle is null) return;

        _editNombre = _detalle.Nombre;
        _editFechaFinPrevista = _detalle.FechaFinPrevista?.ToString("yyyy-MM-dd") ?? string.Empty;
        _editNotas = _detalle.Notas ?? string.Empty;
        _editFechaFinPrevistaNoValida = false;
        _editErrores = new();
        _editError = null;
        _instantaneaEdicion.Fijar(_editNombre, _editFechaFinPrevista, _editNotas);
        _editarVisible = true;
    }

    private void CambiarVisibilidadEditar(bool visible)
    {
        if (!visible && !_guardandoEdicion)
            _editarVisible = false;
    }

    private async Task GuardarEdicionAsync()
    {
        if (_detalle is null) return;

        var id = _detalle.Id;
        _editErrores = new();
        _editError = null;
        _guardandoEdicion = true;

        try
        {
            // Fecha vacía se guarda como «sin fin previsto»; una a medias o ilegible no (la bandera del campo bloquea antes);
            // notas en blanco, como vacías.
            if (_editFechaFinPrevistaNoValida)
            {
                _editError = Comunes["CampoFechaCorregirAntes"];
                return;
            }

            DateOnly? fechaFinPrevista = DateOnly.TryParse(_editFechaFinPrevista, out var fv) ? fv : null;
            var notas = string.IsNullOrWhiteSpace(_editNotas) ? null : _editNotas;

            var resultado = await Mediator.Send(
                new ActualizarProyectoCommand(id, _editNombre, fechaFinPrevista, notas, _detalle.Version));

            if (resultado.EsFallido)
            {
                _editError = resultado.Error.Mensaje;
                return;
            }

            ToastService.Mostrar(Textos["ToastActualizado"], TonoToast.Exito);
            _editarVisible = false;

            if (ProyectoId == id)
                await CargarAsync();
        }
        catch (ValidationException ex)
        {
            _editErrores = ex.Errors
                .GroupBy(e => e.PropertyName)
                .ToDictionary(g => g.Key, g => g.First().ErrorMessage);
        }
        catch (Exception)
        {
            _editError = Textos["ErrorGuardar"];
        }
        finally
        {
            _guardandoEdicion = false;
        }
    }

    // ---- Cerrar proyecto ----

    private bool _cerrarVisible;
    private bool _cerrando;
    private string _fechaCierre = string.Empty;
    private string? _errorCierre;
    private readonly InstantaneaFormulario _instantaneaCierre = new();

    private bool HayCambiosEnElModalDeCierre => _cerrarVisible && (_instantaneaCierre.Difiere(_fechaCierre) || _fechaCierreNoValida);

    /// <summary>
    /// Cierre, nueva fecha de fin al reabrir y alta del técnico con un texto que no es una fecha entera: su valor ya es «»
    /// (no se confirma la fecha propuesta anterior) y la marca bloquea el envío con el aviso de corregirla.
    /// </summary>
    private bool _fechaCierreNoValida, _nuevaFechaFinReabrirNoValida, _nuevoTecnicoFechaAltaNoValida;

    private void AbrirCerrar()
    {
        _fechaCierre = Hoy.ToString("yyyy-MM-dd");
        _errorCierre = null;
        _fechaCierreNoValida = false;
        _instantaneaCierre.Fijar(_fechaCierre);
        _cerrarVisible = true;
    }

    private async Task ConfirmarCerrarAsync()
    {
        if (_detalle is null) return;

        // Un cierre a medias ya llega como «» (no se cierra con la fecha propuesta); la marca pide corregirlo.
        if (_fechaCierreNoValida || !DateOnly.TryParse(_fechaCierre, out var fechaCierre))
        {
            _errorCierre = _fechaCierreNoValida ? Comunes["CampoFechaCorregirAntes"] : Textos["ErrorFechaCierre"];
            return;
        }

        var id = _detalle.Id;
        _cerrando = true;
        _errorCierre = null;

        try
        {
            // Sin Version, como el panel: no cambiarlo sin decidirlo (lista de aceptación, «Cerrar proyecto»).
            var resultado = await Mediator.Send(new CerrarProyectoCommand(id, fechaCierre));

            if (resultado.EsFallido)
            {
                _errorCierre = resultado.Error.Mensaje;
                return;
            }

            ToastService.Mostrar(Textos["ToastCerrado"], TonoToast.Exito);
            _cerrarVisible = false;

            if (ProyectoId == id)
                await CargarAsync();
        }
        finally
        {
            _cerrando = false;
        }
    }

    // ---- Reabrir proyecto ----

    private bool _confirmarReabrirVisible;
    private bool _reabriendo;

    private string MensajeConfirmarReabrir => _detalle is null
        ? string.Empty
        : Textos["ConfirmarReabrirMensaje", _detalle.Nombre, _detalle.FechaCierreReal?.ToString("dd/MM/yyyy") ?? string.Empty];

    /// <summary>
    /// Un evento con la fecha de fin ya pasada (decisión 2026-10-16) se reabre con una fecha de fin nueva, de hoy o
    /// posterior, pedida en el mismo diálogo: sin ella el cierre automático lo volvería a cerrar.
    /// </summary>
    private bool ReabrirPideFechaFin => _detalle is not null && ReabrirEvento.PideNuevaFechaFin(_detalle.Tipo, _detalle.FechaFinPrevista, Hoy);
    private string _nuevaFechaFinReabrir = string.Empty;
    private string? _errorReabrir;

    private async Task ConfirmarReabrirAsync()
    {
        if (_reabriendo || _detalle is null) return;
        if ((ReabrirPideFechaFin && _nuevaFechaFinReabrirNoValida)
            || !ReabrirEvento.LeerNuevaFechaFin(ReabrirPideFechaFin, _nuevaFechaFinReabrir, Hoy, out var nuevaFin))
        {
            _errorReabrir = Textos["ErrorNuevaFechaFinReabrir"];
            return;
        }

        _reabriendo = true;
        var id = _detalle.Id;

        try
        {
            var resultado = await Mediator.Send(new ReabrirProyectoCommand(id, NuevaFechaFinPrevista: nuevaFin));

            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
                return;
            }

            ToastService.Mostrar(Textos["ToastReabierto"], TonoToast.Exito);

            // Si mientras tanto se navegó a otro proyecto, el resultado es del anterior:
            // no se toca ningún diálogo ni lista del que se está viendo ahora.
            if (ProyectoId != id) return;

            _confirmarReabrirVisible = false;
            await CargarAsync();
        }
        finally
        {
            _reabriendo = false;
        }
    }

    // ---- Eliminar proyecto ----

    private bool _restaurando;

    /// <summary>
    /// «Deshacer» del aviso tras eliminar — ver RestaurarProyectoCommand. Se pulsa ya desde el
    /// listado (esta página se dejó al eliminar): si restaura, vuelve a la página del proyecto.
    /// </summary>
    private async Task DeshacerEliminarAsync(Guid id)
    {
        if (_restaurando) return;
        _restaurando = true;

        try
        {
            var resultado = await Mediator.Send(new RestaurarProyectoCommand(id));

            ToastService.Mostrar(
                resultado.EsExitoso ? Textos["ToastRestaurado"].Value : resultado.Error.Mensaje,
                resultado.EsExitoso ? TonoToast.Exito : TonoToast.Error);

            if (resultado.EsExitoso)
                NavigationManager.NavigateTo($"/proyectos/{id}");
        }
        catch (Exception)
        {
            ToastService.Mostrar(Textos["ErrorRestaurar"], TonoToast.Error);
        }
        finally
        {
            _restaurando = false;
        }
    }

    private bool _confirmarEliminarVisible;
    private bool _eliminando;

    private async Task ConfirmarEliminarAsync()
    {
        if (_eliminando || _detalle is null) return;
        _eliminando = true;
        var id = _detalle.Id;

        try
        {
            var resultado = await Mediator.Send(new EliminarProyectoCommand(id));

            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
                return;
            }

            // El proyecto eliminado ya no tiene página: se vuelve al listado, que es donde deja de aparecer.
            // Con «Deshacer», como el listado: el aviso sobrevive a la vuelta al listado.
            ToastService.Mostrar(Textos["ToastEliminado"], TonoToast.Exito, Textos["ToastAccionDeshacer"], () => DeshacerEliminarAsync(id));

            // Si mientras tanto se navegó a otro proyecto, el resultado es del anterior:
            // no se toca ningún diálogo ni lista del que se está viendo ahora.
            if (ProyectoId != id) return;

            _confirmarEliminarVisible = false;
            NavigationManager.NavigateTo("/proyectos");
        }
        catch (Exception)
        {
            ToastService.Mostrar(Textos["ErrorEliminar"], TonoToast.Error);
        }
        finally
        {
            _eliminando = false;
        }
    }

    // ---- Técnicos ----

    private bool _asignarVisible;
    private bool _asignando;
    private bool _cargandoTrabajadores;
    private IReadOnlyList<TrabajadorSelectorDto> _trabajadoresDisponibles = [];
    private string _nuevoTecnicoTrabajadorId = string.Empty;
    private string _nuevoTecnicoFechaAlta = string.Empty;
    private string? _errorTecnico;
    private readonly InstantaneaFormulario _instantaneaTecnico = new();

    /// <summary>Comparado con cómo se abrió: la fecha de hoy que trae puesta no es un cambio.</summary>
    private bool HayCambiosEnAsignar =>
        _asignarVisible && (_instantaneaTecnico.Difiere(_nuevoTecnicoTrabajadorId, _nuevoTecnicoFechaAlta) || _nuevoTecnicoFechaAltaNoValida);

    /// <summary>La acción primaria de la cabecera: asignar con el proyecto abierto, reabrir con él cerrado.</summary>
    private Task AccionPrincipalAsync()
    {
        if (_detalle is { EstaAbierto: true })
            return AbrirAsignarAsync();

        _nuevaFechaFinReabrir = string.Empty;
        _errorReabrir = null;
        _nuevaFechaFinReabrirNoValida = false;
        _confirmarReabrirVisible = true;
        return Task.CompletedTask;
    }

    private async Task AbrirAsignarAsync()
    {
        _nuevoTecnicoTrabajadorId = string.Empty;
        _nuevoTecnicoFechaAlta = Hoy.ToString("yyyy-MM-dd");
        _errorTecnico = null;
        _nuevoTecnicoFechaAltaNoValida = false;
        _instantaneaTecnico.Fijar(_nuevoTecnicoTrabajadorId, _nuevoTecnicoFechaAlta);
        _asignarVisible = true;

        if (_trabajadoresDisponibles.Count > 0)
            return;

        _cargandoTrabajadores = true;
        try
        {
            _trabajadoresDisponibles = await Mediator.Send(
                new ObtenerTrabajadoresParaSelectorQuery(AlcanceSelectorTrabajadores.Cartera), _cancelacion);
        }
        finally
        {
            _cargandoTrabajadores = false;
        }
    }

    private void CambiarVisibilidadAsignar(bool visible)
    {
        if (!visible && !_asignando)
            _asignarVisible = false;
    }

    private async Task AsignarTecnicoAsync()
    {
        if (_detalle is null) return;

        if (!Guid.TryParse(_nuevoTecnicoTrabajadorId, out var trabajadorId))
        {
            _errorTecnico = Textos["ErrorFaltaTecnico"];
            return;
        }

        if (_nuevoTecnicoFechaAltaNoValida || !DateOnly.TryParse(_nuevoTecnicoFechaAlta, out var fechaAlta))
        {
            _errorTecnico = _nuevoTecnicoFechaAltaNoValida ? Comunes["CampoFechaCorregirAntes"] : Textos["ErrorFechaAlta"];
            return;
        }

        _asignando = true;
        _errorTecnico = null;
        var id = _detalle.Id;

        try
        {
            var resultado = await Mediator.Send(new AsignarTecnicoProyectoCommand(id, trabajadorId, fechaAlta));

            if (resultado.EsFallido)
            {
                if (ProyectoId == id)
                    _errorTecnico = resultado.Error.Mensaje;
                return;
            }

            ToastService.Mostrar(Textos["ToastTecnicoAsignado"], TonoToast.Exito);

            // Si mientras tanto se navegó a otro proyecto, el resultado es del anterior:
            // no se toca ningún diálogo ni lista del que se está viendo ahora.
            if (ProyectoId != id) return;

            _asignarVisible = false;
            await CargarTecnicosAsync();
        }
        finally
        {
            _asignando = false;
        }
    }

    // Dar de baja a un técnico lo saca de la facturación por días del proyecto
    // y la aplicación no lo deshace: se confirma antes, como eliminar un proyecto.
    private TecnicoProyectoDto? _tecnicoADarDeBaja;
    private bool _dandoDeBajaTecnico;

    private string MensajeConfirmarBajaTecnico => _tecnicoADarDeBaja is null
        ? string.Empty
        : Textos["ConfirmarBajaTecnicoMensaje", _tecnicoADarDeBaja.TrabajadorNombreCompleto];

    private void CerrarConfirmacionBajaTecnico(bool visible)
    {
        if (!visible && !_dandoDeBajaTecnico)
            _tecnicoADarDeBaja = null;
    }

    private async Task ConfirmarBajaTecnicoAsync()
    {
        if (_dandoDeBajaTecnico || _tecnicoADarDeBaja is not { } tecnico)
            return;

        _dandoDeBajaTecnico = true;
        var id = ProyectoId;
        try
        {
            var resultado = await Mediator.Send(new DesasignarTecnicoProyectoCommand(tecnico.Id, Hoy));

            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
                return;
            }

            ToastService.Mostrar(Textos["ToastTecnicoDeBaja"], TonoToast.Exito);

            if (ProyectoId == id)
                await CargarTecnicosAsync();
        }
        catch (Exception)
        {
            ToastService.Mostrar(Textos["ErrorDarDeBaja"], TonoToast.Error);
        }
        finally
        {
            _dandoDeBajaTecnico = false;

            // Solo se cierra la confirmación de ESTA baja: si se navegó a otro proyecto y
            // allí se abrió otra, esa no es la que acaba de resolverse.
            if (ReferenceEquals(_tecnicoADarDeBaja, tecnico))
                _tecnicoADarDeBaja = null;
        }
    }

    public void Dispose()
    {
        if (_desechado)
            return;
        _desechado = true;
        _ciclo.Cancel();
        _ciclo.Dispose();
    }
}
