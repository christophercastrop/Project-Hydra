using CaeManager.Application.TiposDocumento.Queries.ObtenerEstadoTipoDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Documentos.Components;
using CaeManager.Web.Features.TiposDocumento;
using MediatR;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Documentos.Pages;

/// <summary>
/// Tipo de documento 360 — página (mockup «Tipo Documento 360 página TALVEG», primer incremento): el estado de un tipo de
/// documento en todos los Trabajadores a los que algún Centro se lo exige. Es de consulta: la configuración del tipo sigue
/// en <c>/tipos-documento</c> y el panel de Documento se conserva como consulta rápida (clic en el nombre de la fila).
///
/// <para>
/// Todo sale de una sola consulta, <see cref="ObtenerEstadoTipoDocumentoQuery"/>, que es también la que autoriza: quien no
/// puede leer la página recibe <c>null</c> y ve el mismo error que con un tipo que no existe. La ruta la exige la política <c>PoliticasFichas360.TipoDocumento</c> (equipo o Sesión Privilegiada con acceso total),
/// que tampoco deja montar el circuito; <see cref="RolesDeLaPagina"/> es solo la lista de equipo que usa Documentos.
/// </para>
///
/// <para>
/// Centros y Empresas usan agregados completos de los pares exigidos; Ficha muestra solo campos reales del Tipo.
/// Fuera de este incremento: «Historial», grupo
/// «Sin Centro que lo exija», «Reclamar pendientes», «Pendiente de subir» por plataforma, «Bloqueado», tolerancia en el
/// lateral y las variantes Empresa y Vehículo.
/// </para>
/// </summary>
public partial class TipoDocumentoDetalle : CaeManager.Web.Components.PaginaInteractiva, IDisposable
{
    /// <summary>
    /// Todos los roles salvo Consulta y Cliente (decisión del 2026-10-08). Misma lista que
    /// <see cref="ObtenerEstadoTipoDocumentoQueryHandler.RolesQueVenLaPagina"/>; lo vigila
    /// <c>TipoDocumento360SoloRolesDeGestionTests</c>.
    /// </summary>
    internal const string RolesDeLaPagina =
        $"{Roles.Administrador},{Roles.DireccionCae},{Roles.CoordinadorCae},{Roles.GestorCae}";

    internal const string PestanaTrabajadores = "trabajadores";
    private const string PestanaCentros = "centros";
    private const string PestanaEmpresas = "empresas";
    private const string PestanaFicha = "ficha";

    [Parameter] public Guid TipoDocumentoId { get; set; }

    /// <summary>
    /// La vista, en la URL, como en el resto de fichas 360: recargar, compartir el enlace o volver atrás recupera lo
    /// que se estaba mirando. Ninguno de los tres decide quién entra: eso lo fijan <see cref="RolesDeLaPagina"/> (lista de equipo de la política PoliticasFichas360.TipoDocumento) y la
    /// consulta de Application.
    /// </summary>
    [Parameter, SupplyParameterFromQuery(Name = "pestana")] public string? Pestana { get; set; }

    /// <summary>Contadores de estado marcados, separados por coma (<see cref="SeleccionEstados"/>); sin parámetro, todos.</summary>
    [Parameter, SupplyParameterFromQuery(Name = "estado")] public string? Estado { get; set; }

    /// <summary>Texto del buscador de la lista.</summary>
    [Parameter, SupplyParameterFromQuery(Name = "q")] public string? Busqueda { get; set; }

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ContextWorkspaceService WorkspaceService { get; set; } = default!;
    [Inject] private NavigationManager NavigationManager { get; set; } = default!;

    private readonly CancellationTokenSource _ciclo = new();
    private DrawerGestionDocumento _drawerGestion = default!;

    private EstadoTipoDocumentoDto? _estado;
    private bool _cargando = true;
    private bool _error;
    /// <summary>
    /// La consulta devolvió null: la ficha no está en el Tenant activo (o no existe; es el mismo estado, § 4.5).
    /// No es un fallo transitorio, así que no lleva «Reintentar»: lo pinta <c>FichaNoEncontrada</c>.
    /// </summary>
    private bool _noEncontrada;
    private Guid _tipoCargado;
    private int _carga;

    private IReadOnlySet<string> _estadosMarcados = new HashSet<string>();
    private string _busqueda = string.Empty;
    private string? _estadoDeLaUrl;
    private string? _busquedaDeLaUrl;
    private bool _urlAdoptada;
    private int _pagina = 1;
    private int _tamanoPagina = ObtenerEstadoTipoDocumentoQuery.TamanoPaginaPorDefecto;
    private readonly HashSet<Guid> _desplegadas = [];
    private const string EmpresaSinDato = "sin-empresa";
    private string _empresaDePagina = string.Empty;
    private string _centroDePagina = string.Empty;
    private string _agrupacionDePagina = string.Empty;

    // Estos selectores solo conocen la página recibida; no alteran la consulta ni sus recuentos globales.
    private IReadOnlyList<FilaTrabajadorTipoDocumentoDto> FilasDePaginaVisibles =>
        (_estado?.Filas ?? [])
        .Where(f => string.IsNullOrEmpty(_empresaDePagina) || (_empresaDePagina == EmpresaSinDato ? f.EmpresaId is null : f.EmpresaId?.ToString() == _empresaDePagina))
        .Where(f => string.IsNullOrEmpty(_centroDePagina) || f.Centros.Any(c => c.CentroId.ToString() == _centroDePagina))
        .ToList();

    private IEnumerable<FilaTrabajadorTipoDocumentoDto> FilasDePaginaOrdenadas =>
        _agrupacionDePagina == "empresa"
            ? FilasDePaginaVisibles.GroupBy(f => f.EmpresaId).SelectMany(g => g)
            : FilasDePaginaVisibles;

    private IEnumerable<(Guid Id, string Nombre)> EmpresasDePagina =>
        (_estado?.Filas ?? []).Where(f => f.EmpresaId.HasValue && !string.IsNullOrWhiteSpace(f.EmpresaNombre))
        .Select(f => (Id: f.EmpresaId!.Value, Nombre: f.EmpresaNombre!)).DistinctBy(e => e.Id).OrderBy(e => e.Nombre);

    private IEnumerable<(Guid Id, string Nombre)> CentrosDePagina =>
        (_estado?.Filas ?? []).SelectMany(f => f.Centros).Select(c => (Id: c.CentroId, Nombre: c.CentroNombre))
        .DistinctBy(c => c.Id).OrderBy(c => c.Nombre);

    private void CambiarEmpresaDePagina(string valor) => _empresaDePagina = valor;
    private void CambiarCentroDePagina(string valor) => _centroDePagina = valor;
    private void CambiarAgrupacionDePagina(string valor) => _agrupacionDePagina = valor;

    private void RestablecerVistaDePagina()
    {
        _empresaDePagina = string.Empty;
        _centroDePagina = string.Empty;
        _agrupacionDePagina = string.Empty;
    }

    private void CambiarPestana(string id)
    {
        Pestana = Pestanas.Any(p => p.Id == id) ? id : PestanaTrabajadores;
        NavigationManager.ActualizarFiltroEnUrl("pestana", Pestana == PestanaTrabajadores ? null : Pestana);
    }

    private IReadOnlyList<BreadcrumbElemento> Miguero =>
    [
        new(Textos["MigaDocumentos"]),
        new(_estado?.Nombre ?? Textos["MigaCargando"])
    ];

    private IReadOnlyList<PestanaDefinicion> Pestanas =>
    [
        new(PestanaTrabajadores, Textos["PestanaTrabajadores"])
        {
            Contador = new ContadorPestana(_estado?.Trabajadores ?? 0, Textos["GlosaPestanaTrabajadores"])
        },
        new(PestanaCentros, Textos["PestanaCentros360"]),
        new(PestanaEmpresas, Textos["PestanaEmpresas360"]),
        .. (CajasDeFicha.Count > 0 ? new[] { new PestanaDefinicion(PestanaFicha, Textos["PestanaFicha360"]) } : [])
    ];

    /// <summary>
    /// La pestaña que se enseña. Un <c>?pestana=</c> desconocido cae en Trabajadores, igual que en las demás
    /// fichas, y como es la de por defecto no se escribe en la URL.
    /// </summary>
    private string PestanaActiva => Pestanas.Any(p => p.Id == Pestana) ? Pestana! : PestanaTrabajadores;

    /// <summary>Con algún contador marcado o texto en el buscador, una lista vacía es «nada con ese filtro», no «nadie lo tiene exigido».</summary>
    private bool HayFiltrosActivos => _estadosMarcados.Count > 0 || !string.IsNullOrWhiteSpace(_busqueda);

    private IReadOnlyList<OpcionEstadoRecuento> OpcionesDeEstado =>
        (_estado?.Recuentos ?? [])
        .Select(r => new OpcionEstadoRecuento(r.Grupo.ToString(), TextoGrupo(r.Grupo), r.Filas))
        .ToList();

    /// <summary>
    /// Recarga al cambiar de tipo de documento, y también cuando el filtro cambia en la URL ahí fuera (un enlace, el
    /// botón «atrás»). Lo que cambia la propia página ya lo apuntó antes de navegar y no vuelve a pedir nada.
    /// </summary>
    protected override async Task OnParametersSetAsync()
    {
        var filtroCambio = AdoptarFiltrosDeLaUrl();

        if (_tipoCargado != TipoDocumentoId)
        {
            _tipoCargado = TipoDocumentoId;
            _estado = null;
            _pagina = 1;
            _desplegadas.Clear();
            await CargarAsync();
            return;
        }

        if (filtroCambio)
        {
            _pagina = 1;
            await CargarAsync();
        }
    }

    /// <summary>
    /// Los filtros de la URL se adoptan cuando cambian AHÍ FUERA, no cada vez que se repinta: releerlos siempre pisaría
    /// lo que se está tecleando, porque <c>CampoTexto</c> tarda 300 ms en avisar y la URL va por detrás de la tecla.
    /// <c>?estado=</c> se lee con <see cref="SeleccionEstados.Separar{TEnum}"/>: lo que no es un grupo conocido no filtra.
    /// Devuelve si el filtro que se aplica cambió.
    /// </summary>
    private bool AdoptarFiltrosDeLaUrl()
    {
        var cambio = false;

        if (!_urlAdoptada || !string.Equals(_estadoDeLaUrl, Estado, StringComparison.Ordinal))
        {
            _estadoDeLaUrl = Estado;
            var marcados = SeleccionEstados.Separar<GrupoEstadoTipoDocumento>(Estado).Select(g => g.ToString()).ToHashSet();
            cambio |= !marcados.SetEquals(_estadosMarcados);
            _estadosMarcados = marcados;
        }

        if (!_urlAdoptada || !string.Equals(_busquedaDeLaUrl, Busqueda, StringComparison.Ordinal))
        {
            _busquedaDeLaUrl = Busqueda;
            var busqueda = Busqueda ?? string.Empty;
            cambio |= !string.Equals(busqueda, _busqueda, StringComparison.Ordinal);
            _busqueda = busqueda;
        }

        _urlAdoptada = true;
        return cambio;
    }

    /// <summary>
    /// Carga (o recarga) la página con el filtro y la página actuales. Una respuesta que llega después de otra petición
    /// más nueva se descarta. Solo la primera carga enseña el esqueleto: al filtrar o paginar la lista anterior se queda
    /// hasta que llega la nueva.
    /// </summary>
    private async Task CargarAsync()
    {
        RestablecerVistaDePagina();
        var carga = ++_carga;
        _cargando = _estado is null;
        _error = false;
        // Desmonta FichaNoEncontrada de un Id anterior: «Atrás»/«Adelante» reutilizan la página.
        _noEncontrada = false;

        try
        {
            var estados = _estadosMarcados.Select(Enum.Parse<GrupoEstadoTipoDocumento>).ToList();
            var estado = await Mediator.Send(
                new ObtenerEstadoTipoDocumentoQuery(TipoDocumentoId, estados, _pagina, _tamanoPagina, _busqueda), _ciclo.Token);
            if (carga != _carga) return;

            // null = no existe, no se pide a Trabajadores o quien pregunta no puede leerla: la página no distingue.
            _estado = estado;
            _noEncontrada = estado is null;
            _error = false;
            if (estado is not null)
                _pagina = estado.Pagina;
        }
        catch (OperationCanceledException) when (_ciclo.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (carga == _carga)
            {
                _estado = null;
                _noEncontrada = false;
                _error = true;
            }
        }
        finally
        {
            if (carga == _carga)
                _cargando = false;
        }
    }

    private async Task CambiarEstadosAsync(IReadOnlySet<string> marcados)
    {
        _estadosMarcados = marcados;
        _pagina = 1;
        // En el orden de gravedad del enum, no en el del clic: el mismo filtro da siempre el mismo enlace.
        _estadoDeLaUrl = SeleccionEstados.Unir(Enum.GetNames<GrupoEstadoTipoDocumento>().Where(marcados.Contains));
        NavigationManager.ActualizarFiltroEnUrl("estado", _estadoDeLaUrl);
        await CargarAsync();
    }

    private async Task BuscarAsync(string valor)
    {
        _busqueda = valor;
        _pagina = 1;
        _busquedaDeLaUrl = string.IsNullOrWhiteSpace(valor) ? null : valor;
        NavigationManager.ActualizarFiltroEnUrl("q", valor);
        await CargarAsync();
    }

    /// <summary>
    /// Quitar los filtros también los quita de la URL, en una sola navegación: una lista sin filtro cuya URL siga
    /// llevándolos los repone en cuanto alguien recarga o comparte el enlace.
    /// </summary>
    private async Task QuitarFiltrosAsync()
    {
        _estadosMarcados = new HashSet<string>();
        _busqueda = string.Empty;
        _pagina = 1;
        _estadoDeLaUrl = null;
        _busquedaDeLaUrl = null;
        NavigationManager.ActualizarFiltrosEnUrl(new Dictionary<string, string?> { ["estado"] = null, ["q"] = null });
        await CargarAsync();
    }

    private async Task CambiarPaginaAsync(int pagina)
    {
        _pagina = pagina;
        await CargarAsync();
    }

    private async Task CambiarTamanoPaginaAsync(int tamano)
    {
        _tamanoPagina = tamano;
        _pagina = 1;
        await CargarAsync();
    }

    private void Desplegar(Guid trabajadorId, bool desplegada)
    {
        if (desplegada) _desplegadas.Add(trabajadorId);
        else _desplegadas.Remove(trabajadorId);
    }

    public void Dispose()
    {
        _ciclo.Cancel();
        _ciclo.Dispose();
    }

    // ----- Navegación y acciones -----

    private void IrABreadcrumb(int indice)
    {
        if (indice == 0)
            NavigationManager.NavigateTo("/documentos");
    }

    private void IrAConfiguracionDelTipo() => NavigationManager.NavigateTo("/tipos-documento");

    private void IrAFichaDeTrabajador(Guid trabajadorId) => NavigationManager.NavigateTo($"/trabajadores/{trabajadorId}");

    /// <summary>Consulta rápida: el panel del Documento si la fila tiene uno y, si no, el del Trabajador.</summary>
    private Task AbrirPanelAsync(FilaTrabajadorTipoDocumentoDto fila) => fila.DocumentoId is { } documentoId
        ? WorkspaceService.AbrirAsync(EntidadWorkspace.Documento, documentoId, _estado?.Nombre ?? string.Empty, "informacion")
        : WorkspaceService.AbrirAsync(EntidadWorkspace.Trabajador, fila.TrabajadorId, fila.Nombre, "informacion");

    /// <summary>
    /// La corrección en esta misma ficha: el formulario de documento con el documento de la fila (renovar, o fijar la
    /// fecha de uno sin confirmar) o, si no hay ninguno, el alta con Trabajador y tipo ya elegidos.
    /// </summary>
    private Task CorregirAsync(FilaTrabajadorTipoDocumentoDto fila) =>
        _drawerGestion.AbrirSerieAsync(SerieDeDocumentos, PasoDe(fila));

    private PasoSerieDocumento PasoDe(FilaTrabajadorTipoDocumentoDto fila) =>
        PasoSerieDocumento.DeFilaDeTrabajador(fila.DocumentoId, fila.TrabajadorId, TipoDocumentoId);

    /// <summary>
    /// «Guardar y siguiente»: las filas que piden «Renovar» o «Subir», en el orden en que la lista las pinta. Son las
    /// de la página que se está viendo: la serie no sigue por páginas que no se han cargado.
    /// </summary>
    private IReadOnlyList<PasoSerieDocumento> SerieDeDocumentos =>
        (_estado?.Filas ?? []).Where(f => PasoSerieDocumento.EsDeSerie(f.PeorEstado)).Select(PasoDe).ToList();

    // ----- Presentación -----

    private static int TotalPaginas(EstadoTipoDocumentoDto estado) =>
        Math.Max(1, (int)Math.Ceiling(estado.TotalFiltradas / (double)estado.TamanoPagina));

    private string TextoSePide(RequisitoDocumental requerido) => requerido switch
    {
        RequisitoDocumental.Si => TextosTipos["RequeridoSi"],
        RequisitoDocumental.Condicional => TextosTipos["RequeridoCondicional"],
        _ => TextosTipos["RequeridoNo"]
    };

    /// <summary>Pastilla de exigencia de la cabecera: «Sí, siempre · Obligación legal»; sin autoridad si no se pide siempre.</summary>
    private string TextoExigencia(EstadoTipoDocumentoDto estado) => estado.Requerido == RequisitoDocumental.Si
        ? $"{TextoSePide(estado.Requerido)} · {RequisitoDocumentalUi.TextoNaturaleza(TextosTipos, estado.Naturaleza)}"
        : TextoSePide(estado.Requerido);

    private static TonoBadge TonoExigencia(EstadoTipoDocumentoDto estado) => estado.Requerido switch
    {
        RequisitoDocumental.Si => RequisitoDocumentalUi.Tono(estado.Naturaleza),
        RequisitoDocumental.Condicional => TonoBadge.Advertencia,
        _ => TonoBadge.Neutro
    };

    private static string Iniciales(string nombre) => string.Concat(nombre
        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Take(2)
        .Select(palabra => char.ToUpperInvariant(palabra[0])));

    private string TextoVigencia(int? meses) => meses switch
    {
        null => Textos["VigenciaSinDefinir"],
        1 => Textos["VigenciaMesesUno", 1],
        _ => Textos["VigenciaMesesVarios", meses]
    };

    private string TextoGrupo(GrupoEstadoTipoDocumento grupo) => Textos[$"Estado{grupo}"];

    private string TextoEstado(EstadoDocumento estado) => TextoGrupo(EstadoTipoDocumentoCalculo.Grupo(estado));

    private static TonoBadge TonoEstado(EstadoDocumento estado) => EstadoTipoDocumentoCalculo.Grupo(estado) switch
    {
        GrupoEstadoTipoDocumento.Vencido or GrupoEstadoTipoDocumento.Pendiente => TonoBadge.Peligro,
        GrupoEstadoTipoDocumento.EnTolerancia => TonoBadge.Tolerancia,
        GrupoEstadoTipoDocumento.PorVencer or GrupoEstadoTipoDocumento.SinConfirmar => TonoBadge.Advertencia,
        _ => TonoBadge.Exito
    };

    /// <summary>
    /// Fila con problema: peligro para Vencido y Pendiente; advertencia para En tolerancia y para Por vencer con pocos
    /// días (Urgente). Próximo, Sin confirmar y Vigente no tiñen.
    /// </summary>
    private static TonoFila? TonoDeFila(EstadoDocumento estado) => estado switch
    {
        EstadoDocumento.Vencido or EstadoDocumento.Faltante => TonoFila.Peligro,
        EstadoDocumento.EnTolerancia or EstadoDocumento.EnToleranciaMensual or EstadoDocumento.Urgente => TonoFila.Advertencia,
        _ => null
    };

    /// <summary>«Gestionar» si el estado pide corregir algo (renovar, subir o confirmar van dentro); <c>null</c> si no hay nada que corregir.</summary>
    private static string? TextoAccion(EstadoDocumento estado) =>
        EstadoDocumentoFicha360.PideTrabajo(estado) ? EstadoDocumentoFicha360.TextoAccion : null;

    private string Texto(string clave, params object[] argumentos) => Textos[clave, argumentos].Value;

    private static string Fecha(DateOnly fecha) => fecha.ToString("dd/MM/yyyy");

    /// <summary>La situación del documento en un Centro, en una frase.</summary>
    private string TextoEnCentro(EstadoEnCentroDto centro)
    {
        var vence = centro.FechaVencimiento;
        return centro.Estado switch
        {
            EstadoDocumento.Faltante => Texto("CentroNoHayDocumento"),
            EstadoDocumento.SinConfirmar => Texto("CentroSinFecha"),
            EstadoDocumento.SinCaducidad => Texto("CentroNoCaduca"),
            EstadoDocumento.EnTolerancia when vence is { } v && centro.EnToleranciaHasta is { } hasta =>
                Texto("CentroEnTolerancia", Fecha(v), hasta.ToString("dd/MM")),
            EstadoDocumento.Vencido or EstadoDocumento.EnTolerancia or EstadoDocumento.EnToleranciaMensual when vence is { } v => Texto("CentroVencio", Fecha(v)),
            EstadoDocumento.Urgente or EstadoDocumento.Proximo when vence is { } v => (v.DayNumber - DiaDeNegocio.Hoy().DayNumber) switch
            {
                <= 0 => Texto("CentroCaducaHoy"),
                1 => Texto("CentroCaducaManana"),
                var dias => Texto("CentroCaducaEnDias", dias)
            },
            _ when vence is { } v => Texto("CentroVigenteHasta", Fecha(v)),
            _ => TextoEstado(centro.Estado)
        };
    }
}
