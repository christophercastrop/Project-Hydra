using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Application.Usuarios.Queries.ObtenerRolesNoAsignables;
using CaeManager.Application.Usuarios;
using CaeManager.Application.Usuarios.Commands.AsignarRolACuenta;
using CaeManager.Infrastructure.Identity;
using MediatR;
using CaeManager.Web.Components.DesignSystem;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Localization;
using CaeManager.Web.Features.GestionRoles.Recursos;

namespace CaeManager.Web.Features.GestionRoles.Pages;

public record RolInfoDto(string Nombre, string Descripcion, int CantidadUsuarios);

public record UsuarioPendienteDto(Guid Id, string Email, string NombreCompleto, DateTime FechaCreacion, Guid Version);

public partial class Roles : CaeManager.Web.Components.PaginaIntegrableConfiguracionBase
{
    // Jerarquía de alcance de datos (ver Roles.cs y IAlcanceDatosService) —
    // no es un catálogo editable, cada uno corresponde a un nivel fijo de
    // visibilidad ya implementado en Dashboard, las consultas de listado,
    // etc. Esta página es de referencia y gobierno, no un CRUD de roles.
    private static readonly Dictionary<string, string> DescripcionesPorRol = new()
    {
        [CaeManager.Infrastructure.Identity.Roles.Administrador] =
            "Acceso completo: gestión de usuarios, roles, configuración y auditoría, además de todo el contenido operativo y de negocio, sin restricción de cartera.",
        [CaeManager.Infrastructure.Identity.Roles.DireccionCae] =
            "Ve todo el negocio igual que Administrador (Clientes, Empresas, Documentos, Visitas, Reportes…), sin acceso a las pantallas de configuración del sistema. Junto a Administrador, asigna Gestores CAE a cada Coordinador CAE.",
        [CaeManager.Infrastructure.Identity.Roles.CoordinadorCae] =
            "Ve la cartera combinada de los Gestores CAE que tiene asignados: comparativa de cumplimiento y rendimiento, y puede reasignar Clientes entre ellos (pantalla Supervisión).",
        [CaeManager.Infrastructure.Identity.Roles.GestorCae] =
            "Ve únicamente sus propios Clientes (creados o asignados) y todo lo asociado a ellos: Empresas, Trabajadores, Subcontratas, Asignaciones, Vehículos, Documentos, Reportes y Dashboard.",
        [CaeManager.Infrastructure.Identity.Roles.Consulta] =
            "Solo lectura de todos los datos de negocio, sin ninguna acción de creación, edición o eliminación.",
        [CaeManager.Infrastructure.Identity.Roles.Cliente] =
            "Solo lectura de su propia información: sus Trabajadores, Empresas, Centros y Subcontratas asociadas. Sin ningún tipo de edición.",
        [CaeManager.Infrastructure.Identity.Roles.ControlAcceso] =
            "Portería del Centro: su pantalla es «Mis Centros», con los Centros que le asignan. No tiene cartera ni lee contratos, requisitos ni Trabajadores."
    };

    [Inject] private CaeManager.Infrastructure.Autorizacion.DirectorioUsuariosTenant DirectorioUsuarios { get; set; } = default!;
    [Inject] private IEmailService EmailService { get; set; } = default!;
    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;
    [Inject] private IStringLocalizer<TextosRoles> Textos { get; set; } = default!;
    [Inject] private ILogger<Roles> Logger { get; set; } = default!;

    private string _pestanaActiva = "roles";
    private IReadOnlyList<RolInfoDto> _roles = [];
    private bool _cargando = true;
    private bool _error;

    private IReadOnlyList<UsuarioPendienteDto> _usuariosPendientes = [];
    private readonly Dictionary<Guid, string> _rolElegidoPorUsuario = [];
    private Guid? _asignandoId;

    // Confirmación de la asignación: a quién y QUÉ rol. El rol se congela al
    // pedir la confirmación para que lo que se envía sea exactamente lo que el
    // diálogo acaba de decir.
    private UsuarioPendienteDto? _pendienteAConfirmar;
    private string _rolAConfirmar = CaeManager.Infrastructure.Identity.Roles.Consulta;

    // Cada CargarAsync toma un número; solo la última vigente escribe estado.
    // Hoy la interfaz casi no deja solaparlas —mientras carga no hay botones y
    // el diálogo es modal—, pero un segundo clic en «Reintentar» que llegue al
    // servidor antes de que el navegador reciba el repintado sí lo hace, y sin
    // esto la carga más antigua pisaría a la más nueva si respondiera después.
    private int _versionCarga;

    protected override Task OnInitializedAsync() => CargarAsync();

    // ── Fuente de datos ──────────────────────────────────────────────────
    // Las tres lecturas del directorio pasan por aquí. Son virtuales para que
    // los tests de bUnit controlen cuándo y con qué responden (el directorio
    // es una clase concreta sobre PostgreSQL, sin interfaz que lo cubra). La
    // página no decide nada en ellas: el acotado al tenant, y la diferencia
    // entre cuenta PROPIA y cuenta solo VISIBLE, siguen siendo del directorio.

    /// <summary>Cuántas cuentas propias del tenant activo tiene cada rol.</summary>
    protected virtual Task<IReadOnlyDictionary<string, int>> ContarCuentasPorRolAsync() =>
        DirectorioUsuarios.ContarCuentasPropiasPorRolAsync();

    /// <summary>Cuentas propias del tenant activo que todavía no tienen rol.</summary>
    protected virtual async Task<IReadOnlyList<UsuarioPendienteDto>> ObtenerPendientesAsync() =>
        (await DirectorioUsuarios.ObtenerCuentasPropiasSinRolAsync())
            .Select(u => new UsuarioPendienteDto(u.Id, u.Email ?? string.Empty, u.NombreCompleto, u.FechaCreacion, u.Version))
            .ToList();

    // ── Pestañas ─────────────────────────────────────────────────────────

    /// <summary>Orden visual de la tira: el que siguen las flechas, Inicio y Fin.</summary>
    private static readonly string[] OrdenPestanas = ["roles", "pendientes"];

    private readonly ElementReference[] _referenciasPestanas = new ElementReference[OrdenPestanas.Length];

    // La pestaña a la que una tecla acaba de mover la selección y que aún no
    // tiene el foco. El foco se da DESPUÉS del render, cuando la pestaña ya
    // lleva tabindex="0": darlo antes lo pondría en un botón que el propio
    // render está a punto de cambiar.
    private string? _pestanaPorEnfocar;

    private void CambiarPestana(string pestana) => _pestanaActiva = pestana;

    private void ManejarTeclaPestana(KeyboardEventArgs e, string pestanaActual)
    {
        var indiceActual = Array.IndexOf(OrdenPestanas, pestanaActual);
        var destino = e.Key switch
        {
            "ArrowRight" => (indiceActual + 1) % OrdenPestanas.Length,
            "ArrowLeft" => (indiceActual - 1 + OrdenPestanas.Length) % OrdenPestanas.Length,
            "Home" => 0,
            "End" => OrdenPestanas.Length - 1,
            _ => -1
        };

        if (destino < 0) return;

        CambiarPestana(OrdenPestanas[destino]);
        _pestanaPorEnfocar = OrdenPestanas[destino];
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_pestanaPorEnfocar is not { } pestana) return;

        _pestanaPorEnfocar = null;
        await _referenciasPestanas[Array.IndexOf(OrdenPestanas, pestana)].FocusAsync();
    }

    private static string IdPestana(string pestana) => $"pestana-roles-{pestana}";

    private static string IdPanel(string pestana) => $"panel-roles-{pestana}";

    private string TabIndex(string pestana) => _pestanaActiva == pestana ? "0" : "-1";

    private string ClasePestana(string pestana) => _pestanaActiva == pestana ? "pestana-rol pestana-rol-activa" : "pestana-rol";

    private string AriaSeleccionada(string pestana) => _pestanaActiva == pestana ? "true" : "false";

    private string EtiquetaAccesiblePendientes => $"{_usuariosPendientes.Count} pendientes de asignar";

    private string TituloPendientes =>
        $"{_usuariosPendientes.Count} pendiente(s) de asignar: " +
        string.Join("; ", _usuariosPendientes.Select(p => $"{p.NombreCompleto} ({p.FechaCreacion.EnHoraPeninsular():dd/MM/yyyy HH:mm})"));

    /// <summary>Roles que el selector de pendientes ofrece en el Context Workspace activo.</summary>
    private IReadOnlyList<string> _rolesOfrecidos = CaeManager.Infrastructure.Identity.Roles.Todos.ToList();

    // ── Carga ────────────────────────────────────────────────────────────

    private async Task CargarAsync()
    {
        var version = ++_versionCarga;
        _cargando = true;
        _error = false;
        StateHasChanged();

        try
        {
            // Acotado al tenant activo. Antes se recorrían los seis roles con
            // GetUsersInRoleAsync —que no filtra por tenant— y luego se
            // materializaba UserManager.Users entero para preguntar rol por
            // rol: los recuentos incluían usuarios de otras organizaciones y la
            // lista de pendientes mostraba su nombre y su correo. Ver
            // DirectorioUsuariosTenant, que ya existía para esto y que
            // /usuarios sí usaba.
            var cantidadesPorRol = await ContarCuentasPorRolAsync();
            if (version != _versionCarga) return;

            var pendientes = await ObtenerPendientesAsync();
            if (version != _versionCarga) return;

            // Comodidad, no autoridad (la autoridad es AsignarRolACuentaCommand):
            // en el Context Workspace de otro Tenant no se
            // ofrecen Administrador ni Dirección CAE.
            var noAsignables = await Mediator.Send(new ObtenerRolesNoAsignablesQuery()) ?? [];
            if (version != _versionCarga) return;
            _rolesOfrecidos = [.. CaeManager.Infrastructure.Identity.Roles.Todos.Where(r => !noAsignables.Contains(r))];

            _roles = [.. CaeManager.Infrastructure.Identity.Roles.Todos.Select(nombreRol =>
                new RolInfoDto(
                    CaeManager.Infrastructure.Identity.Roles.NombreVisible(nombreRol),
                    DescripcionesPorRol[nombreRol],
                    cantidadesPorRol.GetValueOrDefault(nombreRol)))];

            _usuariosPendientes = pendientes;
            _idEnfocado = null;
            foreach (var pendiente in pendientes)
                _rolElegidoPorUsuario.TryAdd(pendiente.Id, CaeManager.Infrastructure.Identity.Roles.Consulta);
        }
        catch (Exception ex)
        {
            if (version != _versionCarga) return;

            // ASVS 4.0.3 V7.1.1: solo el tipo de la excepción; su mensaje (o el de su causa) puede citar
            // el nombre o el correo de una cuenta que la carga estaba leyendo.
            Logger.LogError("No se pudieron cargar los roles ni las cuentas pendientes de rol ({TipoExcepcion}).", ex.GetType().Name);
            _error = true;
        }
        finally
        {
            if (version == _versionCarga)
                _cargando = false;
        }
    }

    private string RolElegido(Guid usuarioId) =>
        _rolElegidoPorUsuario.TryGetValue(usuarioId, out var rol) ? rol : CaeManager.Infrastructure.Identity.Roles.Consulta;

    private void CambiarRolElegido(Guid usuarioId, string rol) => _rolElegidoPorUsuario[usuarioId] = rol;

    // ── Confirmación ─────────────────────────────────────────────────────

    private void PedirConfirmacion(UsuarioPendienteDto pendiente)
    {
        _pendienteAConfirmar = pendiente;
        _rolAConfirmar = RolElegido(pendiente.Id);
    }

    private void AlCambiarVisibilidadConfirmacion(bool visible)
    {
        // Mientras se asigna el diálogo no se cierra: el resultado tiene que
        // llegar a alguien que lo esté mirando.
        if (!visible && _asignandoId is null)
            _pendienteAConfirmar = null;
    }

    private string TituloConfirmacion =>
        $"¿Asignar el rol {CaeManager.Infrastructure.Identity.Roles.NombreVisible(_rolAConfirmar)}?";

    private string MensajeConfirmacion => _pendienteAConfirmar is { } pendiente
        ? $"{pendiente.NombreCompleto} ({pendiente.Email}) tendrá el rol " +
          $"{CaeManager.Infrastructure.Identity.Roles.NombreVisible(_rolAConfirmar)} en esta organización y dejará " +
          "de ver la pantalla de espera. Lo que puede ver y hacer depende de ese rol."
        : string.Empty;

    private async Task ConfirmarAsignacionAsync()
    {
        if (_pendienteAConfirmar is not { } pendiente) return;

        try
        {
            await AsignarRolAsync(pendiente, _rolAConfirmar);
        }
        finally
        {
            _pendienteAConfirmar = null;
        }
    }

    // ── Asignación ───────────────────────────────────────────────────────

    private async Task AsignarRolAsync(UsuarioPendienteDto pendiente, string rol)
    {
        _asignandoId = pendiente.Id;
        StateHasChanged();

        try
        {
            // Rol existente, rol asignable desde este Context Workspace y
            // propiedad de la cuenta (antes que su búsqueda) los decide
            // Application (P1-I2): el Id de un usuario de otro Tenant, que la
            // lista de pendientes llegaba a mostrar, bastaba antes para
            // cambiarle el rol.
            var resultado = await Mediator.Send(new AsignarRolACuentaCommand(pendiente.Id, rol, pendiente.Version));
            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);

                // Un rol que no existe o una cuenta que no es de aquí dejan la
                // lista desfasada respecto de lo que se pulsó: se recarga.
                if (resultado.Error.Codigo == AutoridadSobreCuentas.RolDesconocido.Codigo
                    || resultado.Error.Codigo == AutoridadSobreCuentas.NoEncontrado.Codigo
                    || resultado.Error.Codigo == VersionCuenta.Modificada.Codigo
                    || resultado.Error.Codigo == AsignarRolACuentaCommandHandler.CuentaConRol.Codigo)
                    await CargarAsync();
                return;
            }

            var usuario = resultado.Valor;
            ToastService.Mostrar(
                $"Rol \"{CaeManager.Infrastructure.Identity.Roles.NombreVisible(rol)}\" asignado a {usuario.NombreCompleto}.", TonoToast.Exito);

            if (!string.IsNullOrWhiteSpace(usuario.Email))
                await NotificarUsuarioRolAsignadoAsync(usuario.UsuarioId, usuario.Email, usuario.NombreCompleto, rol);

            _rolElegidoPorUsuario.Remove(pendiente.Id);
            await CargarAsync();
        }
        catch (Exception ex)
        {
            // Una excepción sin capturar en un manejador de Blazor Server tumba
            // el circuito entero. Aquí no se sabe si el rol llegó a guardarse,
            // así que se avisa y se recarga: la lista dirá la verdad.
            // ASVS 4.0.3 V7.1.1: solo el tipo de la excepción y el id de la cuenta; el mensaje de un error de
            // Identity o de datos puede citar su correo. Tampoco el rol: sale del selector sin validar y
            // Application lo valida después de consultar el rol efectivo, así que si esa consulta falla el
            // valor llega aquí tal como lo envió el cliente.
            Logger.LogError("No se pudo asignar el rol a {UsuarioId} ({TipoExcepcion}).", pendiente.Id, ex.GetType().Name);
            ToastService.Mostrar("No pudimos asignar el rol. Revisa la lista e inténtalo de nuevo.", TonoToast.Error);
            await CargarAsync();
        }
        finally
        {
            _asignandoId = null;
        }
    }

    private async Task NotificarUsuarioRolAsignadoAsync(Guid usuarioId, string email, string nombreCompleto, string rol)
    {
        // Plantilla mínima a propósito — contenido/diseño final pendiente de
        // definir con el usuario (ver Project-Hydra-Negocio/tecnico/ROADMAP.md). Best-effort: un fallo de
        // envío no debe deshacer la asignación de rol, que ya se guardó — ni
        // tampoco hacerla pasar por fallida, que es lo que ocurría si el
        // servicio de correo lanzaba en vez de devolver un resultado fallido.
        // Pero tampoco se calla: quien asigna el rol recibe una advertencia
        // para avisar por otro medio, porque la persona no sabrá que ya tiene
        // acceso.
        var cuerpo = $"""
            <p>Hola {System.Net.WebUtility.HtmlEncode(nombreCompleto)},</p>
            <p>Tu acceso a {Marca.Nombre} ya está activo, con el rol <strong>{System.Net.WebUtility.HtmlEncode(CaeManager.Infrastructure.Identity.Roles.NombreVisible(rol))}</strong>.</p>
            <p>Ya puedes iniciar sesión con tu cuenta de Microsoft.</p>
            """;

        try
        {
            var resultado = await EmailService.EnviarAsync(email, $"Tu acceso a {Marca.Nombre} ya está activo", cuerpo, TipoAvisoCorreo.Seguridad);
            if (resultado.EsFallido)
            {
                Logger.LogWarning("No se pudo enviar el correo de confirmación de rol a {UsuarioId}.", usuarioId);
                AvisarCorreoNoEnviado(nombreCompleto, email);
            }
        }
        catch (Exception ex)
        {
            // ASVS 4.0.3 V7.1.1: solo el tipo de la excepción; su mensaje (o el de su causa) puede citar la dirección.
            Logger.LogWarning("No se pudo enviar el correo de confirmación de rol a {UsuarioId} ({TipoExcepcion}).",
                usuarioId, ex.GetType().Name);
            AvisarCorreoNoEnviado(nombreCompleto, email);
        }
    }

    private void AvisarCorreoNoEnviado(string nombreCompleto, string email) =>
        ToastService.Mostrar(
            Textos["AvisoCorreoRolNoEnviado", nombreCompleto, email],
            TonoToast.Advertencia);

    // ---- Atajos de lista j/k (I-13 de AUDITORIA-USUARIO-AVANZADO-POST-GEN2) ----

    /// <summary>Fila enfocada por teclado en la pestaña "Pendientes"; cada recarga de la lista la descarta.</summary>
    private Guid? _idEnfocado;

    private string ClaseFila(Guid id) => _idEnfocado == id ? "fila-enfocada" : string.Empty;

    /// <summary>
    /// Solo "j"/"k": recorren las cuentas pendientes. Aquí NO hay "Enter" ni
    /// "x", y es deliberado — la fila no tiene nada que abrir (no hay ficha de
    /// un usuario pendiente) y su única acción es asignar un rol, una
    /// escritura. Atarla a "Enter" convertiría la tecla de "abrir" en una de
    /// "conceder permisos"; cuál deba ser el gesto es una decisión de producto,
    /// no la reparación de este hueco, y queda declarada como tal.
    /// </summary>
    private Task ManejarAtajoAsync(string tecla)
    {
        var visibles = _usuariosPendientes;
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
