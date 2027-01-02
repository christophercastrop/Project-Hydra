using CaeManager.Application.Auditoria;
using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Commands.CrearTenantPropietario;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Usuarios;
using CaeManager.Application.Usuarios.Commands.GenerarActivacionUsuario;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Tenants;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Tenants.Commands.CrearOperadorCaeExterno;

/// <summary>
/// Alta de un Tenant Operador CAE externo (perfil <see cref="PerfilVocabularioTenant.Consultora"/>)
/// nuevo, con su primer Administrador — PD-A9 del diseño de aprovisionamiento de
/// Tenant. Antes de este Command el único sitio que creaba un Tenant con este perfil
/// era <c>DelegacionDemoSeeder</c> (seed de demo, no comando de producto): ninguna
/// Organización SPA externa real podía nacer con su propio Tenant propietario.
///
/// <b>A diferencia de <see cref="CrearClienteDelegante.CrearClienteDeleganteCommand"/>:</b>
/// el Tenant nuevo nace RAÍZ — sin <c>DelegacionTenant</c> ni
/// <c>AsignacionOperadorDelegado</c>. Un Operador CAE externo no está
/// delegado desde nadie: es él quien más tarde delegará Clientes Delegantes
/// hacia sí mismo, con <c>CrearClienteDeleganteCommand</c> ejecutado sobre
/// su Tenant de origen. Ambos comandos exigen la concesión global
/// <see cref="IAutorizacionAdminPlataforma.PuedeGlobalmenteAsync"/>,
/// nunca <c>PuedeSobreTenantAsync</c>, porque el tenant objetivo todavía no
/// existe. Ambas altas requieren que el Tenant activo sea el Tenant de origen de la cuenta.
/// Para emitir el enlace inicial se exige además segundo factor activo y TOTP reciente en la sesión.
///
/// <para>
/// <b>Primer Administrador, en el mismo acto</b> (decisión del propietario,
/// 2026-10-08: «El Actor de Plataforma TALVEG indica correo y nombre del primer
/// Administrador en el mismo acto del alta»). La cuenta nace en el Tenant NUEVO —nunca
/// en el del Actor de Plataforma TALVEG ni en ningún Tenant beneficiario—, con el rol
/// Administrador y sin contraseña: el Command devuelve el token de activación con el
/// que su titular la establece. Aquí no hay Operación de por medio: es el alta del
/// Tenant propietario, y por eso este es el camino propio que
/// <see cref="RolesReservadosAlTenantDeOrigen"/> deja fuera de /usuarios. No existe,
/// a propósito, un Command que siembre un Administrador después sobre un Tenant ya
/// creado.
/// </para>
///
/// <para>
/// <b>Atomicidad</b>: el Tenant, su <c>ParametroSistema</c>, su operación raíz, la
/// cuenta, su rol y el token se escriben y se generan en una sola transacción
/// (<see cref="ITransaccionDeComando"/>); si la cuenta, el rol o el token fallan, no
/// queda ni el Tenant. El token se genera dentro, y dentro del ámbito del Tenant nuevo:
/// si fallara después de confirmar, quedaría un Operador CAE externo con un
/// Administrador al que nadie puede hacer llegar su enlace. Un correo que ya usa otra
/// cuenta —también la de otro Tenant, que quien da el alta no ve— devuelve
/// <see cref="CrearOperadorCaeExternoCommandHandler.PrimerAdministradorNoCreado"/>,
/// con el mismo texto para cualquier fallo de la cuenta.
/// </para>
/// </summary>
[AreaDelEncargo("Tenants")]
public record CrearOperadorCaeExternoCommand(
    string NombreTenantOperador,
    string EmailPrimerAdministrador,
    string NombrePrimerAdministrador) : ICommand<OperadorCaeExternoCreado>;

/// <param name="TenantId">El Tenant propietario del Operador CAE externo recién creado.</param>
/// <param name="PrimerAdministradorUsuarioId">La cuenta, del Tenant nuevo, con rol Administrador.</param>
/// <param name="TokenActivacion">
/// De un solo uso y ya codificado para ir en una URL: con él el primer Administrador
/// establece su contraseña. Este flujo no lo envía por correo; lo entrega quien da el alta.
/// </param>
public record OperadorCaeExternoCreado(Guid TenantId, Guid PrimerAdministradorUsuarioId, string TokenActivacion);

public class CrearOperadorCaeExternoCommandValidator : AbstractValidator<CrearOperadorCaeExternoCommand>
{
    /// <summary>La longitud de <c>Email</c> y <c>UserName</c> en las cuentas de Identity.</summary>
    public const int LongitudMaximaEmail = 256;

    public const int LongitudMaximaNombreAdministrador = 200;

    public CrearOperadorCaeExternoCommandValidator()
    {
        RuleFor(c => c.NombreTenantOperador)
            .NotEmpty().WithMessage("El nombre del Operador CAE externo es obligatorio.")
            .MaximumLength(Tenant.LongitudMaximaNombre);

        RuleFor(c => c.EmailPrimerAdministrador)
            .Cascade(CascadeMode.Stop)
            .NotEmpty().WithMessage("El correo del primer Administrador es obligatorio.")
            .MaximumLength(LongitudMaximaEmail).WithMessage("El correo del primer Administrador es demasiado largo.")
            .EmailAddress().WithMessage("El correo del primer Administrador no tiene forma de correo.");

        RuleFor(c => c.NombrePrimerAdministrador)
            .NotEmpty().WithMessage("El nombre del primer Administrador es obligatorio.")
            .MaximumLength(LongitudMaximaNombreAdministrador)
            .WithMessage("El nombre del primer Administrador es demasiado largo.");
    }
}

public class CrearOperadorCaeExternoCommandHandler(
    ITenantRepository tenantRepositorio,
    IParametroSistemaRepository parametroSistemaRepositorio,
    ICatalogoInicialTenant catalogoInicial,
    IAutorizacionAdminPlataforma autorizacion,
    ICurrentUserService currentUserService,
    ITenantActual tenantActual,
    IAsignacionesOperativasWriter asignacionesWriter,
    IUnitOfWork unitOfWork,
    IAltaEmpresaPropiaDeTenant altaEmpresa,
    IGestionCuentasUsuario cuentas,
    ITransaccionDeComando transaccion,
    ILogger<CrearOperadorCaeExternoCommandHandler> logger)
    : IRequestHandler<CrearOperadorCaeExternoCommand, Result<OperadorCaeExternoCreado>>,
      IRequestHandler<CrearTenantPropietarioCommand, Result<TenantPropietarioCreado>>
{
    /// <summary>
    /// Mismos valores por defecto que <c>CrearClienteDeleganteCommand</c> y
    /// <c>ParametroSistemaSeedData</c> — ver el comentario allí sobre por qué
    /// se repiten en vez de referenciarse (Application no puede depender de
    /// Infrastructure).
    /// </summary>
    private const int UmbralAmbarDiasPorDefecto = 30;
    private const int UmbralRojoDiasPorDefecto = 15;

    /// <summary>
    /// El mismo texto para cualquier fallo de la cuenta, el rol o el token: quien da
    /// el alta no ve las cuentas de otros Tenants, y el motivo de Identity («ese correo
    /// ya está en uso») le diría que existen.
    /// </summary>
    public static readonly Error PrimerAdministradorNoCreado = Error.Crear(
        "OperadorCaeExterno.PrimerAdministradorNoCreado",
        "No pudimos crear la cuenta del primer Administrador. Revisa el correo. No se ha creado el Operador CAE externo.");

    public static readonly Error DatosPrimerAdministradorObligatorios = Error.Crear(
        "OperadorCaeExterno.DatosPrimerAdministradorObligatorios",
        "El correo y el nombre del primer Administrador son obligatorios.");

    public async Task<Result<OperadorCaeExternoCreado>> Handle(CrearOperadorCaeExternoCommand request, CancellationToken cancellationToken)
    {
        // GLOBAL, y no acotada, por el mismo motivo que CrearClienteDeleganteCommand:
        // el tenant objetivo todavía no existe, no hay nada a lo que acotar
        // la autoridad.
        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo<OperadorCaeExternoCreado>(Error.Crear("OperadorCaeExterno.SinUsuario", "No pudimos identificarte. Vuelve a iniciar sesión."));

        if (!await autorizacion.PuedeGlobalmenteAsync(usuarioId.Value, cancellationToken))
            return Result.Fallo<OperadorCaeExternoCreado>(Error.Crear(
                "OperadorCaeExterno.SinPermiso", "Solo la administración de plataforma puede dar de alta un Operador CAE externo."));

        if (!ContextoAltaTenant.EsDeOrigen(await currentUserService.ObtenerTenantOrigenIdAsync(), tenantActual))
            return Result.Fallo<OperadorCaeExternoCreado>(ContextoAltaTenant.FueraDeOrigen);

        if (await ContextoAltaTenant.ComprobarSegundoFactorAsync(currentUserService) is { } errorFactor)
            return Result.Fallo<OperadorCaeExternoCreado>(errorFactor);

        // El validador ya lo exige; se repite porque sin primer Administrador el
        // Tenant nacería sin nadie que pueda entrar, y este handler no lo da por
        // bueno aunque alguien lo invoque sin pasar por la tubería de validación.
        if (string.IsNullOrWhiteSpace(request.EmailPrimerAdministrador) || string.IsNullOrWhiteSpace(request.NombrePrimerAdministrador))
            return Result.Fallo<OperadorCaeExternoCreado>(DatosPrimerAdministradorObligatorios);

        // Trim antes de comprobar, no después: Tenant.EstablecerNombre recorta
        // el nombre al construirse, así que sin este Trim aquí " Operador Sur "
        // pasaría la comprobación aunque ya exista "Operador Sur" (hallazgo de
        // Codex). No cierra la ventana de concurrencia — falta un índice único
        // en TenantConfiguration, gap preexistente compartido con
        // CrearClienteDeleganteCommand, fuera de alcance de este incremento.
        var nombreNormalizado = request.NombreTenantOperador.Trim();
        if (await tenantRepositorio.ExisteConNombreAsync(nombreNormalizado, cancellationToken))
            return Result.Fallo<OperadorCaeExternoCreado>(Error.Crear("OperadorCaeExterno.NombreDuplicado", "Ya existe una organización con este nombre."));

        // Perfil Consultora: cómo el tenant se ve a sí mismo (lista de
        // Empresas gestionadas, no "Mi empresa" singular) — DDL-072, capa de
        // presentación pura, declarado aquí explícitamente y nunca inferido.
        var tenantOperador = new Tenant(nombreNormalizado, PerfilVocabularioTenant.Consultora);
        tenantOperador.HabilitarComoOperadorCaeExterno();

        var alta = await CrearRaizAsync(tenantOperador, null, request.EmailPrimerAdministrador,
            request.NombrePrimerAdministrador, PrimerAdministradorNoCreado, cancellationToken);
        return alta.EsFallido
            ? Result.Fallo<OperadorCaeExternoCreado>(alta.Error)
            : Result.Exito(new OperadorCaeExternoCreado(alta.Valor.TenantId,
                alta.Valor.PrimerAdministradorUsuarioId, alta.Valor.TokenActivacion));
    }

    public async Task<Result<TenantPropietarioCreado>> Handle(CrearTenantPropietarioCommand request, CancellationToken cancellationToken)
    {
        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo<TenantPropietarioCreado>(Error.Crear(
                "TenantPropietario.SinUsuario", "No pudimos identificarte. Vuelve a iniciar sesión."));

        if (!await autorizacion.PuedeGlobalmenteAsync(usuarioId.Value, cancellationToken))
            return Result.Fallo<TenantPropietarioCreado>(Error.Crear(
                "TenantPropietario.SinPermiso", "Solo la administración de plataforma puede dar de alta una organización."));

        if (!ContextoAltaTenant.EsDeOrigen(await currentUserService.ObtenerTenantOrigenIdAsync(), tenantActual))
            return Result.Fallo<TenantPropietarioCreado>(ContextoAltaTenant.FueraDeOrigen);

        if (await ContextoAltaTenant.ComprobarSegundoFactorAsync(currentUserService) is { } errorFactor)
            return Result.Fallo<TenantPropietarioCreado>(errorFactor);

        if (!CifPropietarioTenant.EsValido(request.Cif))
            return Result.Fallo<TenantPropietarioCreado>(ErroresCrearTenantPropietario.CifNoValido);
        if (string.IsNullOrWhiteSpace(request.EmailPrimerAdministrador) || string.IsNullOrWhiteSpace(request.NombrePrimerAdministrador))
            return Result.Fallo<TenantPropietarioCreado>(ErroresCrearTenantPropietario.FalloTecnico);

        var nombre = request.NombreOrganizacion.Trim();
        if (await tenantRepositorio.ExisteConNombreAsync(nombre, cancellationToken))
            return Result.Fallo<TenantPropietarioCreado>(Error.Crear(
                "TenantPropietario.NombreDuplicado", "Ya existe una organización con este nombre."));

        var tenant = new Tenant(nombre, PerfilVocabularioTenant.ClienteDirecto);
        var empresa = (request.RazonSocial, Cif: ValidadorIdentificacion.Normalizar(request.Cif)!);
        return await CrearRaizAsync(tenant, empresa, request.EmailPrimerAdministrador,
            request.NombrePrimerAdministrador, ErroresCrearTenantPropietario.FalloTecnico, cancellationToken);
    }

    // Los dos comandos comparten una única frontera de escritura. La cuenta de Identity requiere
    // el Id explícito del Tenant nuevo, sin Coordinador CAE, Cliente empresarial ni permiso sensible.
    private async Task<Result<TenantPropietarioCreado>> CrearRaizAsync(
        Tenant tenant, (string RazonSocial, string Cif)? empresaPropia, string correo, string nombre,
        Error falloCuenta, CancellationToken cancellationToken)
    {
        var primerAdministrador = new NuevaCuentaUsuario(correo.Trim(), nombre.Trim(), tenant.Id, null, null, false)
        {
            DistinguirCorreoNoValido = empresaPropia is not null,
        };

        Result FalloDelPaso(string paso, Error causa, Error errorVisible)
        {
            logger.LogError("Falló el paso {Paso} del alta del primer Administrador con el código {Codigo}.", paso, causa.Codigo);
            return Result.Fallo(errorVisible);
        }

        Guid primerAdministradorId = default;
        var tokenActivacion = string.Empty;
        var escribiendoCuenta = false;
        Result escrita;

        // Ámbito explícito contra su PROPIO Id — mismo mecanismo que
        // CrearClienteDeleganteCommand y DelegacionDemoSeeder.AprovisionarTenantClienteAsync
        // (Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md § 8.4). La transacción se
        // abre DENTRO del ámbito y no al revés: las coordenadas de sesión de la RLS
        // (app.tenant_id) se fijan al abrir la conexión, y la transacción la mantiene
        // abierta hasta el final. Abierta fuera, la cuenta se escribiría con el Tenant
        // de quien da el alta como Tenant activo y la política de alta de cuentas la
        // rechazaría.
        using (AmbitoDeActivacionInicial.Abrir(tenant))
        {
            try
            {
                escrita = await transaccion.EjecutarAsync(async ct =>
                {
                    // Cada reintento de la estrategia de ejecución empieza de cero.
                    primerAdministradorId = default;
                    tokenActivacion = string.Empty;
                    escribiendoCuenta = false;

                    tenantRepositorio.Agregar(tenant);

                    // Todo tenant necesita esta fila: ObtenerKpisDashboardQuery la lee
                    // con SingleAsync() y falla si no existe.
                    parametroSistemaRepositorio.Agregar(new ParametroSistema(UmbralAmbarDiasPorDefecto, UmbralRojoDiasPorDefecto));
                    catalogoInicial.AgregarAlTenantActivo();

                    await asignacionesWriter.AsegurarOperacionRaizAsync(
                        tenant.Id, tenant.CreadoEnUtc, ct);

                    await unitOfWork.SaveChangesAsync(ct);

                    if (empresaPropia is { } empresa)
                    {
                        var guardada = await altaEmpresa.GuardarAsync(empresa.RazonSocial, empresa.Cif, ct);
                        if (guardada.EsFallido)
                            return guardada;
                    }

                    escribiendoCuenta = true;

                    var creada = await cuentas.CrearAsync(primerAdministrador, ct);
                    if (creada.EsFallido)
                    {
                        var revisarCorreo = empresaPropia is not null && creada.Error.Codigo is
                            IGestionCuentasUsuario.CodigoCorreoDuplicado or IGestionCuentasUsuario.CodigoCorreoNoValido;
                        return FalloDelPaso("Cuenta", creada.Error,
                            revisarCorreo ? ErroresCrearTenantPropietario.PrimerAdministradorNoCreado : falloCuenta);
                    }
                    primerAdministradorId = creada.Valor.Id;

                    var rol = await cuentas.AsignarRolAsync(primerAdministradorId, AutoridadSobreCuentas.Administrador, creada.Valor.Version, ct);
                    if (rol.EsFallido)
                        return FalloDelPaso("Rol", rol.Error, falloCuenta);

                    // Durante el alta o un reintento puede caducar el TOTP o desactivarse el segundo factor.
                    if (await ContextoAltaTenant.ComprobarSegundoFactorAsync(currentUserService) is { } errorFactor)
                        return Result.Fallo(errorFactor);

                    var token = await cuentas.GenerarTokenActivacionAsync(primerAdministradorId, ct);
                    if (token.EsFallido)
                        return FalloDelPaso("Token", token.Error, falloCuenta);
                    tokenActivacion = token.Valor.TokenCodificado;
                    // Tras volver del delegado puede perderse la confirmación. En el alta con Empresa
                    // propia ese desenlace no se puede presentar como un rechazo de la cuenta.
                    if (empresaPropia is not null)
                        escribiendoCuenta = false;

                    return Result.Exito();
                }, cancellationToken);
            }
            catch (Exception ex) when (escribiendoCuenta
                && (ex is DbUpdateException || (empresaPropia is not null && ex is not OperationCanceledException)))
            {
                // La transacción ya se deshizo y el contexto quedó vacío (ITransaccionDeComando).
                // Se captura fuera de la lambda a propósito: dentro le quitaría a la
                // estrategia de ejecución los fallos transitorios que sí reintenta.
                //
                // Como en /usuarios, ante un duplicado el Actor de Plataforma TALVEG
                // puede saber que el correo está en uso, pero no en qué Tenant.
                if (empresaPropia is null)
                    logger.LogError("El alta del Operador CAE externo no pudo escribir la cuenta de su primer Administrador; no se creó el Tenant. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
                else
                    logger.LogError("No se pudo escribir la cuenta del primer Administrador del Tenant propietario. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
                return Result.Fallo<TenantPropietarioCreado>(empresaPropia is not null && cuentas.EsConflictoDeCorreo(ex)
                    ? ErroresCrearTenantPropietario.PrimerAdministradorNoCreado : falloCuenta);
            }
        }

        if (escrita.EsFallido)
            return Result.Fallo<TenantPropietarioCreado>(escrita.Error);

        return Result.Exito(new TenantPropietarioCreado(tenant.Id, primerAdministradorId, tokenActivacion));
    }
}

// Solo estos dos flujos pueden abrir la transacción de activación inicial. El Tenant
// procede del alta o de la búsqueda autorizada en la base, nunca de un Id del formulario.
file static class AmbitoDeActivacionInicial
{
    public static IDisposable Abrir(Tenant tenant) =>
        AmbitoTenantExplicito.Establecer(tenant.Id);
}

/// <summary>Continuación del alta desde Plataforma con el mismo segundo factor que la emisión inicial.</summary>
public sealed class ReemisionInicialPorPlataforma(
    ICurrentUserService usuario,
    IActorAuditoria auditoria,
    ISesionPrivilegiadaActual sesion,
    IAutorizacionAdminPlataforma autorizacion,
    ITenantActual actual,
    ITenantsQueryContext tenants,
    IAuditoriaQueryContext historial,
    ITransaccionDeComando transaccion,
    IAdministradoresDelTenant administradores,
    IDirectorioUsuariosService directorio,
    IGestionCuentasUsuario cuentas)
{
    internal async Task<Result<ActivacionEmitida>> EmitirAsync(
        GenerarActivacionUsuarioCommand.ActivacionInicial solicitud, CancellationToken ct)
    {
        var origen = await usuario.ObtenerTenantOrigenIdAsync();
        if (!ContextoAltaTenant.EsDeOrigen(origen, actual)
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } id
            || await auditoria.ObtenerAsync() != ActorAuditoria.Normal(id)
            || await sesion.RevalidarAsync(ct) is not null
            || !await autorizacion.PuedeGlobalmenteAsync(id, ct))
            return Result.Fallo<ActivacionEmitida>(AutoridadSobreCuentas.SinAutoridad);

        if (await ContextoAltaTenant.ComprobarSegundoFactorAsync(usuario) is { } errorFactor)
            return Result.Fallo<ActivacionEmitida>(errorFactor);

        // El nombre se contrasta en la base. No se revela qué dato no coincide ni si
        // hay una cuenta ya activada, desactivada o de otra organización.
        var rechazo = AutoridadSobreCuentas.NoEncontrado;
        if (string.IsNullOrWhiteSpace(solicitud.Organizacion) || string.IsNullOrWhiteSpace(solicitud.Correo))
            return Result.Fallo<ActivacionEmitida>(rechazo);

        var nombre = solicitud.Organizacion.Trim();
        var destinos = await tenants.Tenants.AsNoTracking().Where(t => t.Nombre == nombre).Take(2).ToListAsync(ct);
        if (destinos is not [var destino] || destino.Id == origen || destino.Estado != EstadoTenant.Activo
            || await AutorizacionAccesoSoporte.EsOrganizacionDePlataformaAsync(destino.Id, tenants, ct))
            return Result.Fallo<ActivacionEmitida>(rechazo);

        using var ambito = AmbitoDeActivacionInicial.Abrir(destino);
        ActivacionEmitida? emitida = null;
        // Si se pierde la respuesta del COMMIT, la fila de auditoría permite recuperar
        // la emisión sin volver a invalidar el enlace. La pantalla trata la incertidumbre.
        var resultado = await transaccion.EjecutarConRecuperacionAsync(async token =>
        {
            emitida = null;
            await administradores.BloquearAsync(destino.Id, token);
            // Una concesión puede caducar mientras esperamos el candado. El directorio
            // incluye las cuentas pendientes y los bloqueos temporales en el recuento.
            if (!await autorizacion.PuedeGlobalmenteAsync(id, token)
                || !await tenants.Tenants.AnyAsync(t => t.Id == destino.Id && t.Nombre == nombre
                    && t.Estado == EstadoTenant.Activo, token)
                || await AutorizacionAccesoSoporte.EsOrganizacionDePlataformaAsync(destino.Id, tenants, token))
                return Result.Fallo(rechazo);

            var habilitadas = await directorio.ObtenerCuentasActivasConRolAsync(
                destino.Id, AutoridadSobreCuentas.Administrador, token);
            if (habilitadas is not [var unica] || !await EsCuentaDelAltaAsync(destino.Id, unica, token))
                return Result.Fallo(rechazo);

            var cuenta = await cuentas.ObtenerAsync(unica, token);
            if (cuenta is not { EsPropiaDelTenantActual: true, Activa: true, PendienteActivacion: true }
                || !cuenta.Roles.Contains(AutoridadSobreCuentas.Administrador)
                || !string.Equals(cuenta.Email, solicitud.Correo.Trim(), StringComparison.Ordinal))
                return Result.Fallo(rechazo);

            // Tras consultar el destino, todo rechazo es indistinguible aunque cambie el segundo factor.
            if (await ContextoAltaTenant.ComprobarSegundoFactorAsync(usuario) is not null)
                return Result.Fallo(rechazo);

            // Identity relee la cuenta, comprueba contraseña y acceso externo, rota el sello
            // y audita. Si cambió incluso el correo entre lecturas, revertimos todo.
            var enlace = await cuentas.GenerarTokenActivacionAsync(unica, token);
            if (enlace.EsFallido || !VersionCuenta.Coincide(cuenta.Version, enlace.Valor.VersionAnterior))
                return Result.Fallo(rechazo);

            emitida = enlace.Valor with { UsuarioInicialId = unica };
            return Result.Exito();
        }, ct);
        return resultado.EsExitoso && emitida is not null
            ? Result.Exito(emitida)
            : Result.Fallo<ActivacionEmitida>(rechazo);
    }

    // La única cuenta habilitada hoy podría ser posterior al alta. CrearRaizAsync
    // registra al mismo Actor real al crear el Tenant y su primera cuenta. Si falta
    // ese rastro o no se distingue la primera cuenta, Plataforma no puede reemitir.
    private Task<bool> EsCuentaDelAltaAsync(Guid tenantId, Guid cuentaId, CancellationToken ct)
    {
        var altas = historial.RegistrosAuditoria.Where(r => r.TenantId == tenantId && r.Accion == "Creado");
        var cuentasCreadas = altas.Where(r => r.EntidadTipo == EntidadTipoAuditoria.Usuario);
        return cuentasCreadas.AnyAsync(c => c.EntidadId == cuentaId
            && c.ActorRealUsuarioId != null && c.UsuarioId == c.ActorRealUsuarioId
            && c.ViaAcceso == TipoViaAccesoAuditoria.Normal
            && altas.Any(t => t.EntidadTipo == nameof(Tenant) && t.EntidadId == tenantId
                && t.ActorRealUsuarioId == c.ActorRealUsuarioId && t.FechaUtc <= c.FechaUtc)
            && !cuentasCreadas.Any(otra => otra.EntidadId != cuentaId && otra.FechaUtc <= c.FechaUtc), ct);
    }
}
