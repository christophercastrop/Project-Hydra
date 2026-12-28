using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;
using CaeManager.Domain.Tenants;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using CaeManager.Application.Tenants.Encargo;

namespace CaeManager.Application.Tenants.Commands.CrearDelegacionTenant;

/// <summary>
/// Crea un Delegated Workspace: autoriza a la Consultora
/// <paramref name="TenantConsultoraId"/> a operar sobre el Cliente Delegante
/// <paramref name="TenantClienteId"/> (ADR-004 § 5.3). No concede acceso a
/// ningún usuario por sí sola: las personas entran después por una Asignación de Cartera
/// que decide el propio Operador CAE externo (<c>ICatalogoIncorporacionCartera.IncorporarAsync</c>,
/// desde <c>/usuarios</c> o al aceptar una solicitud de cartera).
///
/// <para>
/// <b>Incremento 1b del aprovisionamiento</b> (decisión del propietario, 2026-09-22,
/// opción 1′): es el comando con el que el Administrador de un Tenant propietario YA
/// existente autoriza a un Operador CAE externo desde <c>/delegaciones</c>. El Actor de
/// Plataforma TALVEG solo preselecciona el Operador con un enlace que no escribe nada;
/// el clic del Administrador es la instrucción documentada (RGPD art. 28) y queda en
/// la auditoría genérica con su propio Actor real. TALVEG no tiene camino para
/// ejecutarlo: la autorización exige pertenecer al Tenant propietario.
/// </para>
///
/// <para>
/// La parte que recibe el acceso tiene que ser un Operador CAE externo
/// (<see cref="OperadorCaeExternoElegible"/>), no cualquier Tenant existente: la pantalla
/// del 1b es la primera vía de la interfaz que deja elegirlo. Y un Tenant propietario
/// no puede tener dos Operadores CAE externos con la operación completa a la vez
/// (índice <c>IX_AsignacionesOperacion_DelegacionTotalVigente</c>); aquí se rechaza con
/// un mensaje en vez de dejar que la base lo corte con una excepción. Si hay que
/// sustituir al anterior, primero se revoca su vínculo.
/// </para>
/// </summary>
[AreaDelEncargo("Tenants")]
public record CrearDelegacionTenantCommand(Guid TenantConsultoraId, Guid TenantClienteId) : ICommand<Guid>;

public class CrearDelegacionTenantCommandValidator : AbstractValidator<CrearDelegacionTenantCommand>
{
    public CrearDelegacionTenantCommandValidator()
    {
        RuleFor(c => c.TenantConsultoraId).NotEmpty().WithMessage("Selecciona la Consultora.");
        RuleFor(c => c.TenantClienteId).NotEmpty().WithMessage("Selecciona la organización que delega.");
        RuleFor(c => c)
            .Must(c => c.TenantConsultoraId != c.TenantClienteId)
            .WithMessage("Una organización no puede delegarse acceso a sí misma.");
    }
}

public class CrearDelegacionTenantCommandHandler(
    IDelegacionTenantRepository repositorio, ITenantsQueryContext tenantsContext,
    IAsignacionesOperativasWriter asignacionesWriter,
    IAutorizacionDelegacionTenant autorizacion, ICurrentUserService currentUserService,
    IUnitOfWork unitOfWork, ITransaccionDeComando transaccion,
    IAsignacionAutomaticaDePrincipal asignacionAutomatica, ITenantActual tenantActual,
    IOutboundCerradoTenantTec outboundCerrado)
    : IRequestHandler<CrearDelegacionTenantCommand, Result<Guid>>
{
    public static readonly Error PrincipalNoAsignado = Error.Crear(
        "DelegacionTenant.PrincipalNoAsignado",
        "No pudimos completar la autorización: la organización autorizada cambió mientras tanto. No se ha guardado nada; vuelve a intentarlo.");

    public async Task<Result<Guid>> Handle(CrearDelegacionTenantCommand request, CancellationToken cancellationToken)
    {
        // La autoridad va primero, antes incluso de comprobar que los tenants
        // existan: quien no puede gestionar estas delegaciones tampoco debería
        // poder averiguar, por la diferencia entre dos mensajes de error, qué
        // identificadores de tenant corresponden a organizaciones reales.
        //
        // Y la autoridad es del CLIENTE DELEGANTE, no de la Consultora ni de la
        // plataforma (ADR-004 § 12.2): quien concede acceso a unos datos es su
        // dueño. Que Hydra no pueda iniciar una delegación por su cuenta es § 11.1.
        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo<Guid>(Error.Crear(
                "DelegacionTenant.SinUsuario", "No pudimos identificarte. Vuelve a iniciar sesión."));

        var tenantPropietarioId = request.TenantClienteId;
        if (!await autorizacion.PuedeGestionarDelegacionesAsync(
                usuarioId.Value, tenantPropietarioId, cancellationToken))
            return Result.Fallo<Guid>(Error.Crear(
                "DelegacionTenant.NoAutorizado",
                "Solo un administrador de la organización que delega puede autorizar el acceso a sus datos."));

        // Abrir la Asignación de Operación delegada es escribir datos del Tenant
        // propietario, y la política WITH CHECK de esa tabla exige que sea el
        // Tenant activo. Desde un Workspace operativo derivado ajeno se rechaza
        // aquí, con un error propio, antes de escribir nada. Esta guarda solo
        // restringe: la autoridad ya se decidió arriba contra el Tenant que el
        // comando nombra, nunca contra el Tenant activo.
        if (tenantActual.TenantId != tenantPropietarioId)
            return Result.Fallo<Guid>(Error.Crear(
                "DelegacionTenant.NoAutorizado",
                "Para autorizar el acceso, entra en la organización que delega."));

        // Verificación de Ids ajenos — ver P0-1 de Project-Hydra-Negocio/MATURITY_REVIEW.md.
        // Tenant es catálogo global (Entity, no EntidadConTenant): la consulta
        // no lleva filtro de tenant a propósito, un Id de Tenant es válido
        // cross-tenant por diseño (ADR-004).
        //
        // Y no basta con que exista: tiene que ser un Operador CAE externo. Un Tenant
        // propietario cualquiera, o el Tenant de plataforma, no reciben operación
        // delegada por esta vía (TALVEG no es Operador CAE por defecto, ADR-011 § 1).
        if (!await tenantsContext.Tenants
                .Where(t => t.Id == request.TenantConsultoraId)
                .AnyAsync(OperadorCaeExternoElegible.Predicado, cancellationToken))
            return Result.Fallo<Guid>(Error.Crear(
                "DelegacionTenant.ConsultoraNoEncontrada", "No encontramos ese Operador CAE externo."));

        // D3 (EP-4: sin línea Outbound, el Tenant TEC participante no es Operador CAE de nadie). El behavior ya decidió por
        // el Tenant beneficiario, que es el Tenant activo; aquí se decide por el Tenant de origen del Operador CAE que recibe
        // la operación. Va después de confirmar que es un Operador CAE externo, con el mismo error que el resto de D3.
        // shortcut: ese Tenant no es el activo, así que un Tenant TEC marcado con línea Vigente se cierra en falso
        // (LimiteTenantTecDelOperadorCae).
        if (await outboundCerrado.EstaCerradoAsync(request.TenantConsultoraId, cancellationToken))
            return Result.Fallo<Guid>(ErroresLimiteTenantTec.OutboundCerrado);

        // El Cliente Delegante tampoco puede ser el Tenant de plataforma: TALVEG nunca
        // es Tenant propietario que delega operación a un Operador CAE externo (ADR-011
        // § 1). Defensa en profundidad — la consulta que resuelve el candidato
        // (AutorizarOperadorCaeExternoQueries) ya lo excluye, pero este comando es quien
        // escribe de verdad y no debe depender solo de que la pantalla se comporte
        // (hallazgo de Codex, alto, sobre el incremento 1b). Mismo mensaje que "no
        // existe": no hace falta que quien pregunta sepa que acertó el Id de plataforma.
        //
        // El nombre se lee aquí, ya con la autoridad confirmada: quien llega es
        // Administrador de este Tenant propietario, así que su propio nombre no
        // le revela nada. Los mensajes de antes de la autoridad no lo llevan.
        var nombreOrganizacionQueDelega = await tenantsContext.Tenants
            .Where(t => t.Id == request.TenantClienteId && !t.EsPlataforma)
            .Select(t => t.Nombre)
            .SingleOrDefaultAsync(cancellationToken);
        if (nombreOrganizacionQueDelega is null)
            return Result.Fallo<Guid>(Error.Crear(
                "DelegacionTenant.ClienteNoEncontrado", "No encontramos la organización que delega."));

        if (await repositorio.ExisteActivaAsync(request.TenantConsultoraId, request.TenantClienteId, cancellationToken))
            return Result.Fallo<Guid>(Error.Crear(
                "DelegacionTenant.YaActiva",
                $"Ya existe una delegación activa entre esta Consultora y «{nombreOrganizacionQueDelega}»."));

        // Otro Operador CAE externo con la operación completa: la base ya lo
        // prohíbe (una sola delegación total vigente por Tenant propietario y
        // servicio). Se comprueba sobre el vínculo del propio Tenant propietario,
        // que quien llega aquí ya administra: no revela nada de terceros.
        if (await tenantsContext.DelegacionesTenant.AnyAsync(
                d => d.TenantClienteId == request.TenantClienteId
                     && d.TenantConsultoraId != request.TenantConsultoraId
                     && d.Activa
                     && d.Proposito == PropositoDelegacion.OperadorExterno,
                cancellationToken))
            return Result.Fallo<Guid>(Error.Crear(
                "DelegacionTenant.OtroOperadorVigente",
                "Tu organización ya tiene otro Operador CAE externo activo. Para cambiar de Operador CAE externo, pide a Soporte TALVEG que retire su acceso."));

        // La delegación, su operación y el principal por escalado (ADR-011 § 2.7, enmienda
        // 2026-10-08, punto 4) se confirman juntos: la operación nace sin carteras y, si el
        // Operador CAE tiene una sola persona en el primer perfil con alguien (Coordinador CAE →
        // Dirección CAE → Administrador), recibe la cartera principal aquí mismo. Con varias, o
        // sin nadie, la operación queda en la alerta de ese Operador CAE. Todo lo que se añade
        // al contexto se crea dentro: un reintento de la estrategia de ejecución empieza de cero.
        Guid delegacionId = default;
        var escrita = await transaccion.EjecutarConcesionAsync(async ct =>
        {
            var delegacion = new DelegacionTenant(request.TenantConsultoraId, request.TenantClienteId);
            repositorio.Agregar(delegacion);
            delegacionId = delegacion.Id;

            // Doble escritura. El propietario de los datos es el Cliente Delegante
            // y el operador es la Consultora — el orden importa y es justo el que
            // encarna "delegación de acceso, no de propiedad".
            var operacion = await asignacionesWriter.AbrirOperacionDelegadaAsync(
                request.TenantClienteId, request.TenantConsultoraId, delegacion.CreadoEnUtc, vigenciaHasta: null, ct);

            // La comprobación de OtroOperadorVigente de arriba no cierra la ventana
            // entre dos autorizaciones concurrentes sobre el mismo Tenant
            // propietario: el índice único IX_AsignacionesOperacion_
            // DelegacionTotalVigente sigue siendo la barrera real, y una carrera
            // perdedora sale como DbUpdateException sin traducir (hallazgo E de la
            // revisión puente del incremento 1b, Baja). NO se traduce aquí a
            // propósito: Application no puede depender de Npgsql.PostgresException
            // para distinguirla de otro DbUpdateException real sin cruzar la
            // frontera de capas (FronterasDeCapaTests); traducirla exige mover la
            // comprobación de ConstraintName a Infrastructure, incremento aparte.
            // El Workspace operativo derivado ajeno ya no llega hasta aquí: se
            // rechaza arriba con DelegacionTenant.NoAutorizado, antes de escribir.
            // La política WITH CHECK de las Asignaciones de Operación sigue siendo
            // la defensa de fondo si esa guarda faltara.
            await unitOfWork.SaveChangesAsync(ct);

            // Quien ejecuta es el Administrador del Tenant propietario: la RLS de cuentas no le
            // enseña las del Operador CAE, así que hoy esto no asigna a nadie y la operación nace
            // en la alerta del Operador CAE (IAsignacionAutomaticaDePrincipal lo explica).
            return await asignacionAutomatica.AlAbrirOperacionAsync(operacion, ct)
                ? Result.Exito()
                : Result.Fallo(PrincipalNoAsignado);
        }, cancellationToken);

        return escrita.EsFallido ? Result.Fallo<Guid>(escrita.Error) : Result.Exito(delegacionId);
    }
}
