using CaeManager.Application.Common;
using CaeManager.Application.Auditoria.Queries;
using CaeManager.Application.Centros.Commands.RestaurarCentro;
using CaeManager.Application.Clientes.Commands.RestaurarCliente;
using CaeManager.Application.Documentos.Commands.RestaurarDocumento;
using CaeManager.Application.Empresas.Commands.RestaurarEmpresa;
using CaeManager.Application.Gestiones.Commands.RestaurarGestion;
using CaeManager.Application.Proyectos.Commands.RestaurarProyecto;
using CaeManager.Application.Trabajadores.Commands.RestaurarTrabajador;
using CaeManager.Application.Usuarios.Queries.ObtenerNombreCuenta;
using CaeManager.Application.Vehiculos.Commands.RestaurarVehiculo;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Auditoria.Recursos;
using Microsoft.Extensions.Localization;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Identity;

namespace CaeManager.Web.Features.Auditoria.Pages;

public partial class Auditoria : CaeManager.Web.Components.PaginaIntegrableConfiguracionBase
{
    // Catálogo fijo de agregados de dominio auditables (ver
    // AuditoriaInterceptor: EntidadTipo es el nombre simple de la clase), más
    // las excepciones de Identity, que no son entidades de CaeManager.Domain
    // — AuditoriaInterceptor.ResolverTipoEId las nombra explícitamente en
    // castellano (ver EntidadTipoAuditoria, la única fuente de esos nombres:
    // así el filtro crece con el interceptor en vez de quedarse atrás y
    // esconder del desplegable un tipo que sí se está registrando).
    private static readonly string[] TiposEntidad =
        [.. new[] { "Cliente", "Empresa", "Centro", "Trabajador", "TipoDocumento", "Documento", "Asignacion", "ParametroSistema",
            // Credenciales de plataformas externas: aparecen sobre todo por sus
            // lecturas (RegistroAuditoria.AccionAccesoDatoSensible).
            "CanalGestionDocumental", "CredencialAccesoEmpresa", "CredencialAccesoSubcontrata", "AccesoPlataformaCaeEmpresa",
            // Adjuntos de correo: aparecen sobre todo por sus descargas.
            "AdjuntoMensaje",
            // Solicitudes de certificación de la TGSS: también por las descargas de su justificante.
            "SolicitudCertificacionTgss" },
            .. EntidadTipoAuditoria.TodosLosDeIdentidad];

    /// <summary>
    /// Las tres entidades de auditoría del control de acceso físico (O0-1): la credencial, el registro de una entrada o
    /// una salida y la comprobación de una credencial en el Centro. Se ofrecen con su rótulo (<see cref="NombreEntidad"/>)
    /// y su nombre de tipo como valor: el filtro de servidor compara <c>EntidadTipo</c> tal cual.
    /// </summary>
    private static readonly string[] TiposAccesoFisico =
    [
        nameof(CredencialAcceso),
        nameof(RegistroAcceso),
        RegistroAuditoria.EntidadTipoComprobacionCredencial,
    ];

    [Inject] private IStringLocalizer<TextosAuditoria> Textos { get; set; } = default!;
    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private RoleManager<IdentityRole<Guid>> RoleManager { get; set; } = default!;
    [Inject] private PuertaAccesoDatos PuertaAccesoDatos { get; set; } = default!;
    [Inject] private NavigationManager NavigationManager { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;

    [SupplyParameterFromQuery(Name = "entidad")]
    public string? EntidadTipoInicial { get; set; }

    private ResultadoPaginado<RegistroAuditoriaListaDto>? _resultado;
    private Dictionary<Guid, string> _usuariosPorId = new();
    private Dictionary<Guid, string> _rolesPorId = new();

    /// <summary>
    /// Cuentas cuyo nombre no se sirvió porque la lectura bajo una Sesión Privilegiada no quedó registrada (ver
    /// <see cref="CargarAsync"/>). Se pintan como «Nombre no disponible», no como «—» ni como «usuario eliminado».
    /// </summary>
    private readonly HashSet<Guid> _nombresNoServidos = [];
    private bool _cargando = true;
    private bool _error;
    private string? _filtroEntidadTipo;

    /// <summary>
    /// Rango de fechas (<c>yyyy-MM-dd</c>, día de negocio) que se consulta y se enseña. «Desde» arranca en
    /// los últimos <see cref="RangoFechasAuditoria.DiasPorDefecto"/> días: la tabla está particionada por
    /// fecha y sin cota inferior el recuento y la paginación recorren todo el historial (M-21).
    /// «Hasta» vacío es «hasta ahora». Vaciar «Desde» consulta todo el historial, a petición expresa.
    /// </summary>
    private string _desde = RangoFechasAuditoria.DesdePorDefecto().ToString(RangoFechasAuditoria.FormatoFecha);
    private string _hasta = string.Empty;
    private int _generacionFiltros;
    private int _pagina = 1;
    private const int TamanoPagina = 30;
    private readonly HashSet<Guid> _restaurando = [];

    /// <summary>Identifica la carga vigente; ver <see cref="CargarAsync"/>.</summary>
    private int _versionCarga;

    /// <summary>
    /// Identity no encuentra el Id. La RLS de AspNetUsers (P1-M1) deja ver en este
    /// Tenant a todo actor de su auditoría, así que no es una cuenta de otro Tenant
    /// oculta: no existe.
    /// </summary>
    private const string UsuarioNoEncontrado = "(usuario eliminado)";

    /// <summary>
    /// Los 6 roles de <see cref="Roles.Todos"/> son fijos y seedeados en la
    /// migración base — este mensaje es una guarda defensiva, no un caso
    /// esperado en producción (mismo criterio que <see cref="UsuarioNoEncontrado"/>).
    /// Sin paréntesis propios, a diferencia de <see cref="UsuarioNoEncontrado"/>:
    /// el marcado ya envuelve <see cref="NombreRolAfectado"/> entre paréntesis.
    /// </summary>
    private const string RolNoEncontrado = "rol eliminado";

    protected override Task OnInitializedAsync()
    {
        // Los [Parameter] ya están asignados en este punto (SetParametersAsync
        // corre antes de OnInitialized) — se lee aquí y no solo en
        // OnParametersSet porque en el primer render OnInitializedAsync se
        // ejecuta ANTES que OnParametersSet, y esta carga inicial necesita el
        // filtro ya resuelto.
        _filtroEntidadTipo = string.IsNullOrWhiteSpace(EntidadTipoInicial) ? null : EntidadTipoInicial;
        return CargarAsync();
    }

    /// <summary>
    /// Re-sincroniza el filtro con la URL en navegaciones posteriores dentro
    /// de la propia página (volver atrás o adelante, abrir una URL compartida).
    ///
    /// <para>
    /// Los cambios que inicia la propia página los recarga su manejador, no
    /// este método, para no depender del timing del router (P1-18 de
    /// Project-Hydra-Negocio/MATURITY_REVIEW.md): cuando llegan aquí, el filtro ya
    /// coincide con la URL y no se hace nada. Solo recarga cuando la URL trae
    /// un filtro DISTINTO del que enseña la página, que es lo que pasa al
    /// volver atrás. Antes solo cambiaba el filtro: el desplegable y el enlace
    /// de exportar pasaban a decir una cosa mientras la tabla seguía
    /// enseñando las filas de otra consulta.
    /// </para>
    /// </summary>
    protected override Task OnParametersSetAsync()
    {
        var filtroDeLaUrl = string.IsNullOrWhiteSpace(EntidadTipoInicial) ? null : EntidadTipoInicial;
        if (filtroDeLaUrl == _filtroEntidadTipo)
            return Task.CompletedTask;

        _filtroEntidadTipo = filtroDeLaUrl;
        _pagina = 1;
        return CargarAsync();
    }

    /// <summary>
    /// Carga la página vigente de la auditoría.
    ///
    /// <para>
    /// Filtro y página se capturan al empezar, y la respuesta se descarta si
    /// al volver del <c>await</c> ya no es la carga vigente: sin esto, cambiar
    /// de filtro mientras la carga anterior sigue en vuelo dejaba que la
    /// respuesta VIEJA, si llegaba la última, pintara sus filas bajo el
    /// desplegable y el enlace de exportar del filtro NUEVO — un rastro de
    /// auditoría que enseña filas de otra consulta es exactamente lo que esta
    /// pantalla no puede permitirse.
    /// </para>
    /// </summary>
    private async Task CargarAsync()
    {
        var version = ++_versionCarga;
        var filtro = _filtroEntidadTipo;
        var pagina = _pagina;
        var desdeUtc = RangoFechasAuditoria.DesdeUtc(RangoFechasAuditoria.Interpretar(_desde));
        var hastaUtc = RangoFechasAuditoria.HastaUtcExclusivo(RangoFechasAuditoria.Interpretar(_hasta));

        _cargando = true;
        _error = false;
        StateHasChanged();

        try
        {
            var resultado = await Mediator.Send(new ObtenerAuditoriaQuery(filtro, UsuarioId: null, pagina, TamanoPagina, DesdeUtc: desdeUtc, HastaUtc: hastaUtc));
            if (version != _versionCarga)
                return;

            // Además del autor (UsuarioId), para los tipos de Identity
            // EntidadId TAMBIÉN es un Id de ApplicationUser — la cuenta
            // afectada. Sin resolverlo aquí, una fila "RolDeUsuario /
            // Creado" no dice a quién se le concedió el rol (hallazgo de
            // Codex antes de abrir la PR que introdujo esta auditoría): el
            // registro es correcto en base de datos, pero la pantalla no
            // podía responder el caso que la auditoría existe para responder.
            var idsFaltantes = resultado.Elementos
                .SelectMany(r => EntidadTipoAuditoria.TodosLosDeIdentidad.Contains(r.EntidadTipo)
                    ? new Guid?[] { r.UsuarioId, r.EntidadId, r.ActorRealUsuarioId }
                    : new Guid?[] { r.UsuarioId, r.ActorRealUsuarioId })
                .Where(id => id is not null && !_usuariosPorId.ContainsKey(id.Value))
                .Select(id => id!.Value)
                .Distinct()
                .ToList();

            // Hallazgo P1 de Codex (4ª ronda): sin esto, "RolDeUsuario /
            // Creado" decía A QUIÉN se le concedió un rol pero no CUÁL —no se
            // podía distinguir una concesión de Administrador de una de
            // Consulta, justo el caso más grave que esta auditoría existe
            // para responder. RolId ya viaja resuelto desde Application (ver
            // RegistroAuditoriaListaDto.RolId); aquí solo falta el nombre.
            var rolesFaltantes = resultado.Elementos
                .Select(r => r.RolId)
                .Where(id => id is not null && !_rolesPorId.ContainsKey(id.Value))
                .Select(id => id!.Value)
                .Distinct()
                .ToList();

            // Por la puerta: RoleManager no pasa por MediatR y esta carga corre
            // en paralelo con los componentes del layout sobre el mismo
            // DbContext scoped (ver PuertaAccesoDatos).
            await PuertaAccesoDatos.EjecutarAsync(async () =>
            {
                foreach (var id in idsFaltantes)
                {
                    try
                    {
                        var usuario = await Mediator.Send(new ObtenerNombreCuentaQuery(id));
                        _usuariosPorId[id] = usuario?.NombreCompleto ?? usuario?.Email ?? UsuarioNoEncontrado;
                        _nombresNoServidos.Remove(id);
                    }
                    catch (LecturaPrivilegiadaNoRegistradaException)
                    {
                        // Bajo una Sesión Privilegiada cuya lectura no quedó registrada (issue #2001) el nombre no se
                        // sirve, igual que en la exportación (AuditoriaEndpoints.NombreDeCuentaAsync): esa cuenta sale
                        // como «Nombre no disponible» y la página no cae entera. No entra en la caché para que la
                        // próxima carga lo vuelva a intentar.
                        _nombresNoServidos.Add(id);
                    }
                }

                foreach (var id in rolesFaltantes)
                {
                    var rol = await RoleManager.FindByIdAsync(id.ToString());
                    _rolesPorId[id] = rol?.Name is { } codigo ? Roles.NombreVisible(codigo) : RolNoEncontrado;
                }
            });

            // La caché de nombres sí puede quedarse lo resuelto por una carga
            // superada (un nombre por Id no depende del filtro); las filas no.
            if (version != _versionCarga)
                return;

            _resultado = resultado;
            _idEnfocado = null;
        }
        catch (Exception)
        {
            if (version == _versionCarga)
                _error = true;
        }
        finally
        {
            if (version == _versionCarga)
                _cargando = false;
        }
    }

    private Task FiltrarPorEntidadAsync(string? entidadTipo)
    {
        _filtroEntidadTipo = string.IsNullOrWhiteSpace(entidadTipo) ? null : entidadTipo;
        _pagina = 1;
        NavigationManager.ActualizarFiltroEnUrl("entidad", entidadTipo);
        return CargarAsync();
    }

    private Task CambiarDesdeAsync(string valor)
    {
        _desde = valor;
        _pagina = 1;
        return CargarAsync();
    }

    private Task CambiarHastaAsync(string valor)
    {
        _hasta = valor;
        _pagina = 1;
        return CargarAsync();
    }

    /// <summary>
    /// Filtros de la página (tipo de entidad y rango de fechas). Separa "no hay registros" de "ninguno con
    /// este filtro": son situaciones opuestas y la primera, dicha a quien
    /// acaba de filtrar, hace creer que la auditoría no registra nada.
    /// </summary>
    private bool HayFiltrosActivos =>
        !string.IsNullOrWhiteSpace(_filtroEntidadTipo) || !string.IsNullOrEmpty(_desde) || !string.IsNullOrEmpty(_hasta);

    /// <summary>
    /// La condición va en una propiedad y no en la plantilla a propósito: el
    /// trinquete <c>ListasDistinguenVacioPorFiltroTests</c> reconoce la guarda
    /// con <c>[^)]*</c>, que no cruza un paréntesis, así que un
    /// <c>if ((a || b) &amp;&amp; HayFiltrosActivos)</c> le pasa desapercibido y
    /// da falsa alarma. Es la dirección segura de fallo para un trinquete
    /// —avisa de más, nunca de menos— y sale más barato adoptar su idioma que
    /// aflojarlo.
    /// </summary>
    private bool SinRegistros => _resultado is null || _resultado.Elementos.Count == 0;

    /// <summary>
    /// La página ya cargada. Solo se usa en la rama que <see cref="SinRegistros"/>
    /// descarta, donde nunca es null — pero el compilador no puede verlo a
    /// través de una propiedad, y CI compila con <c>-warnaserror</c>.
    /// </summary>
    private ResultadoPaginado<RegistroAuditoriaListaDto> Resultado => _resultado!;

    /// <summary>Quita todo: tipo de entidad y rango. Es la única vía, junto a vaciar «Desde», a todo el historial.</summary>
    private Task LimpiarFiltrosAsync()
    {
        _generacionFiltros++;
        _desde = string.Empty;
        _hasta = string.Empty;
        return FiltrarPorEntidadAsync(null);
    }

    private Task IrAPaginaAsync(int pagina)
    {
        _pagina = pagina;
        return CargarAsync();
    }

    /// <summary>
    /// Lleva el tipo de entidad y el rango vigentes: el Excel contiene lo que la pantalla enseña. Sin rango
    /// (campos vacíos) no añade fechas y el endpoint exporta todo el historial.
    /// </summary>
    private string EnlaceExportar
    {
        get
        {
            var parametros = new List<string>();
            if (_filtroEntidadTipo is not null)
                parametros.Add($"entidad={Uri.EscapeDataString(_filtroEntidadTipo)}");
            if (RangoFechasAuditoria.Interpretar(_desde) is { } desde)
                parametros.Add($"desde={desde.ToString(RangoFechasAuditoria.FormatoFecha)}");
            if (RangoFechasAuditoria.Interpretar(_hasta) is { } hasta)
                parametros.Add($"hasta={hasta.ToString(RangoFechasAuditoria.FormatoFecha)}");
            return parametros.Count == 0 ? "/auditoria/exportar.xlsx" : "/auditoria/exportar.xlsx?" + string.Join("&", parametros);
        }
    }

    /// <summary>
    /// El filtro vigente llegó por la URL y no es de las entidades principales
    /// del desplegable: se ofrece como opción propia para que el control no
    /// diga «Todas» sobre una tabla filtrada.
    /// </summary>
    private bool FiltroFueraDelCatalogo =>
        _filtroEntidadTipo is not null && !TiposEntidad.Contains(_filtroEntidadTipo) && !TiposAccesoFisico.Contains(_filtroEntidadTipo);

    /// <summary>
    /// Nombre que lee la persona para un <c>EntidadTipo</c> (el nombre simple de la clase del dominio, que es lo que
    /// guarda el registro y lo que viaja en la URL y en el filtro). Sale de <c>TextosAuditoria</c>, es-ES y ca-ES,
    /// con la clave <c>Entidad_{tipo}</c>. Un tipo sin texto (el interceptor registra el nombre de CUALQUIER entidad
    /// del dominio) se muestra con un rótulo genérico y nunca con el identificador interno.
    /// </summary>
    private string NombreEntidad(string entidadTipo) => RotulosAuditoria.Entidad(Textos, entidadTipo);

    /// <summary>Nombre que lee la persona para una acción registrada; misma regla que <see cref="NombreEntidad"/>, con la clave <c>Accion_{accion}</c>.</summary>
    private string NombreAccion(string accion) => RotulosAuditoria.Accion(Textos, accion);

    private string NombreUsuario(Guid? usuarioId) =>
        usuarioId is null ? "Sistema"
        : _usuariosPorId.TryGetValue(usuarioId.Value, out var nombre) ? nombre
        : _nombresNoServidos.Contains(usuarioId.Value) ? Textos["ActorRealNombreNoDisponible"].Value
        : "—";

    /// <summary>
    /// Solo para los tipos de Identity: la cuenta afectada (EntidadId es
    /// un Id de ApplicationUser en todos ellos, ver
    /// AuditoriaInterceptor.ResolverTipoEId). <c>null</c> para el resto de
    /// entidades, que no tienen esta ambigüedad ("Cliente" ya nombra la fila
    /// en su propio EntidadTipo visualmente, aunque tampoco resuelva un
    /// nombre — deuda compartida, no la abre esta pantalla).
    /// </summary>
    private string? NombreEntidadAfectada(RegistroAuditoriaListaDto registro) =>
        EntidadTipoAuditoria.TodosLosDeIdentidad.Contains(registro.EntidadTipo)
            ? NombreUsuario(registro.EntidadId)
            : null;

    /// <summary>
    /// Solo para "RolDeUsuario" con <see cref="RegistroAuditoriaListaDto.RolId"/>
    /// resuelto (hallazgo P1 de Codex, 4ª ronda): qué rol concreto se
    /// concedió o revocó, para mostrarlo junto a la cuenta afectada.
    /// <c>null</c> cuando el marcador no se pudo extraer del JSON histórico
    /// (fila anterior a este cambio, o el hueco residual documentado en
    /// <c>ObtenerAuditoriaQueryHandler.ExtraerRolId</c>) — la fila sigue
    /// mostrando la cuenta afectada sin el rol, no un error.
    /// </summary>
    private string? NombreRolAfectado(RegistroAuditoriaListaDto registro) =>
        registro.RolId is { } rolId ? _rolesPorId.GetValueOrDefault(rolId, "—") : null;

    private string? ClaseUsuario(Guid? usuarioId) =>
        usuarioId is not null && _usuariosPorId.GetValueOrDefault(usuarioId.Value) == UsuarioNoEncontrado
            ? "usuario-no-resuelto"
            : null;

    /// <summary>
    /// El Actor real de una impersonación. «Nombre no disponible» cubre solo una cuenta que no existe o que no se puede
    /// leer (también cuando la lectura bajo una Sesión Privilegiada no quedó registrada); no se finge un «usuario
    /// eliminado», que afirmaría una causa sin comprobar. No oculta la identidad del Actor de Plataforma TALVEG: la
    /// política <c>cuentas_lectura</c> deja al Tenant leer la cuenta que figura como <c>ActorRealUsuarioId</c> en sus
    /// registros, así que el Administrador ve el nombre de la cuenta de Soporte TALVEG que actuó.
    /// </summary>
    private string NombreActorReal(Guid? actorRealId) =>
        actorRealId is { } id && _usuariosPorId.GetValueOrDefault(id) is { } nombre && nombre != UsuarioNoEncontrado
            ? nombre
            : Textos["ActorRealNombreNoDisponible"];

    private static bool EsAccionDeAccesoFisico(string accion) => accion is
        RegistroAuditoria.AccionCredencialEmitida or RegistroAuditoria.AccionCredencialRegenerada
        or RegistroAuditoria.AccionCredencialRevocada or RegistroAuditoria.AccionEntradaRegistrada
        or RegistroAuditoria.AccionSalidaRegistrada or RegistroAuditoria.AccionEntradaRectificada or RegistroAuditoria.AccionCredencialComprobada;

    private bool EstaRestaurando(RegistroAuditoriaListaDto registro) => _restaurando.Contains(registro.Id);

    private async Task RestaurarAsync(RegistroAuditoriaListaDto registro)
    {
        _restaurando.Add(registro.Id);
        StateHasChanged();

        Result resultado = registro.EntidadTipo switch
        {
            "Cliente" => await Mediator.Send(new RestaurarClienteCommand(registro.EntidadId)),
            "Empresa" => await Mediator.Send(new RestaurarEmpresaCommand(registro.EntidadId)),
            "Centro" => await Mediator.Send(new RestaurarCentroCommand(registro.EntidadId)),
            "Trabajador" => await Mediator.Send(new RestaurarTrabajadorCommand(registro.EntidadId)),
            "Documento" => await Mediator.Send(new RestaurarDocumentoCommand(registro.EntidadId)),
            "Vehiculo" => await Mediator.Send(new RestaurarVehiculoCommand(registro.EntidadId)),
            "Proyecto" => await Mediator.Send(new RestaurarProyectoCommand(registro.EntidadId)),
            "Gestion" => await Mediator.Send(new RestaurarGestionCommand(registro.EntidadId)),
            _ => Result.Fallo(Error.Crear("Auditoria.NoRestaurable", "Esta entidad no se puede restaurar."))
        };

        _restaurando.Remove(registro.Id);
        ToastService.Mostrar(
            resultado.EsFallido ? resultado.Error.Mensaje
            : registro.EntidadTipo == "Trabajador" ? Textos["TrabajadorRestaurado"].Value
            : $"{NombreEntidad(registro.EntidadTipo)} restaurado(a) correctamente.",
            resultado.EsExitoso ? TonoToast.Exito : TonoToast.Error);

        if (resultado.EsExitoso)
            await CargarAsync();
        else
            StateHasChanged();
    }

    // ---- Atajos de lista j/k (I-13 de AUDITORIA-USUARIO-AVANZADO-POST-GEN2) ----

    /// <summary>Fila enfocada por teclado; cada carga de página descarta el foco.</summary>
    private Guid? _idEnfocado;

    private string ClaseFila(Guid id) => _idEnfocado == id ? "fila-enfocada" : string.Empty;

    /// <summary>
    /// Solo "j"/"k": recorren la página visible del registro. Aquí NO hay
    /// "Enter" ni "x" y es deliberado — la mitad de las filas no tiene acción
    /// y la otra mitad ofrece "Restaurar", que deshace una baja lógica. Atar
    /// "Enter" a una restauración convertiría la tecla de "abrir" en una de
    /// revertir datos; qué gesto merece, si alguno, es decisión de producto.
    /// </summary>
    private Task ManejarAtajoAsync(string tecla)
    {
        var visibles = Resultado.Elementos;
        if (visibles.Count == 0 || (tecla != "j" && tecla != "k")) return Task.CompletedTask;

        var indice = -1;
        if (_idEnfocado is not null)
            for (var i = 0; i < visibles.Count; i++)
                if (visibles[i].Id == _idEnfocado) indice = i;

        _idEnfocado = tecla == "j"
            ? visibles[Math.Min(indice + 1, visibles.Count - 1)].Id
            : visibles[indice <= 0 ? 0 : indice - 1].Id;

        StateHasChanged();
        return Task.CompletedTask;
    }
}
