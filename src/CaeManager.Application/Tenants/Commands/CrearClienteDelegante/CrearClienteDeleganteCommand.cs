using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Tenants;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Tenants.Commands.CrearClienteDelegante;

/// <summary>
/// Alta de un Tenant propietario que delega en el Operador CAE externo de origen
/// de la cuenta. Exige administración global vigente y que el Tenant activo
/// coincida con el Tenant de origen (ADR-004 § 12.2).
///
/// Crea una <see cref="DelegacionTenant"/> activa y asigna a quien la crea
/// como Gestor CAE del Operador CAE externo en la misma operación.
///
/// A propósito NO copia el catálogo de <c>TipoDocumento</c> del tenant #1
/// (a diferencia de <c>DelegacionDemoSeeder</c>): ese catálogo de 40+ tipos
/// es una conveniencia de demo, no necesariamente lo que un Cliente
/// Delegante real necesita — la pantalla /tipos-documento ya permite darlos
/// de alta uno a uno tras crear el tenant, sin forzar una copia completa que
/// nadie pidió (YAGNI, ver Project-Hydra-Negocio/tecnico/PROJECT.md).
/// </summary>
[AreaDelEncargo("Tenants")]
public record CrearClienteDeleganteCommand(string NombreTenantCliente) : ICommand<Guid>;

public class CrearClienteDeleganteCommandValidator : AbstractValidator<CrearClienteDeleganteCommand>
{
    public CrearClienteDeleganteCommandValidator()
    {
        RuleFor(c => c.NombreTenantCliente)
            .NotEmpty().WithMessage("El nombre de la organización es obligatorio.")
            .MaximumLength(Tenant.LongitudMaximaNombre);
    }
}

public class CrearClienteDeleganteCommandHandler(
    ITenantRepository tenantRepositorio,
    IDelegacionTenantRepository delegacionRepositorio,
    IAsignacionOperadorDelegadoRepository asignacionRepositorio,
    IParametroSistemaRepository parametroSistemaRepositorio,
    IAutorizacionAdminPlataforma autorizacion,
    ICurrentUserService currentUserService,
    ITenantActual tenantActual,
    IAsignacionesOperativasWriter asignacionesWriter,
    IUnitOfWork unitOfWork, ITransaccionDeComando transaccion,
    IOutboundCerradoTenantTec outboundCerrado)
    : IRequestHandler<CrearClienteDeleganteCommand, Result<Guid>>
{
    /// <summary>
    /// Umbrales por defecto de alerta (ámbar/rojo, en días) para el
    /// ParametroSistema de un tenant nuevo — mismos valores que
    /// ParametroSistemaSeedData usa para el tenant #1. Se repiten aquí en
    /// vez de referenciarla porque esa clase vive en Infrastructure.Persistence.Seed,
    /// y Application no puede depender de Infrastructure — mismo motivo por
    /// el que CrearAsignacionOperadorDelegadoCommand repite los roles de
    /// Infrastructure.Identity.Roles en vez de importarlos.
    /// </summary>
    private const int UmbralAmbarDiasPorDefecto = 30;
    private const int UmbralRojoDiasPorDefecto = 15;

    /// <summary>
    /// Rol con el que queda operando quien crea el Cliente Delegante — mismo
    /// default que DelegacionDemoSeeder.RolOperadorDelegadoDemo. Gestor CAE
    /// y no Administrador/Consulta: puede trabajar de inmediato sobre el
    /// workspace sin heredar privilegios de administración de la
    /// organización del cliente (mismo criterio que CrearAsignacionOperadorDelegadoCommand).
    /// </summary>
    private const string RolInicialOperadorDelegado = "GestorCae";

    public async Task<Result<Guid>> Handle(CrearClienteDeleganteCommand request, CancellationToken cancellationToken)
    {
        // GLOBAL, y no acotada, porque el tenant objetivo TODAVÍA NO EXISTE: no
        // hay nada a lo que acotar la autoridad. Es la asimetría que el
        // inventario de A1 dejó fijada y que no debe diluirse.
        //
        // El tenant de origen sigue siendo la Consultora operadora —eso no
        // cambia—, pero ya no es la fuente de la autoridad. Y esto NO concede
        // capacidad genérica sobre DelegacionTenant: crear una delegación
        // arbitraria sobre un tenant existente sigue exigiendo ser Administrador
        // del Cliente Delegante (Incremento H, ADR-004 § 12.2).
        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo<Guid>(Error.Crear("ClienteDelegante.SinUsuario", "No pudimos identificarte. Vuelve a iniciar sesión."));

        if (!await autorizacion.PuedeGlobalmenteAsync(usuarioId.Value, cancellationToken))
            return Result.Fallo<Guid>(Error.Crear(
                "ClienteDelegante.SinPermiso",
                $"Solo la administración de plataforma puede dar de alta la organización «{request.NombreTenantCliente}»."));

        var tenantOrigenId = await currentUserService.ObtenerTenantOrigenIdAsync();
        if (tenantOrigenId is null)
            return Result.Fallo<Guid>(Error.Crear(
                "ClienteDelegante.SinTenantDeOrigen", "No pudimos determinar desde qué organización operas."));

        if (!ContextoAltaTenant.EsDeOrigen(tenantOrigenId, tenantActual))
            return Result.Fallo<Guid>(ContextoAltaTenant.FueraDeOrigen);

        // D3 (EP-4: sin línea Outbound, el Tenant TEC participante no es Operador CAE de nadie). El Tenant cliente nace sin
        // el marcador; el Operador CAE es el Tenant de origen de quien ejecuta, y si Outbound está cerrado para él no recibe
        // la delegación ni la operación. La guarda anterior garantiza que se comprueba el Tenant activo.
        if (await outboundCerrado.EstaCerradoAsync(tenantOrigenId.Value, cancellationToken))
            return Result.Fallo<Guid>(ErroresLimiteTenantTec.OutboundCerrado);

        if (await tenantRepositorio.ExisteConNombreAsync(request.NombreTenantCliente, cancellationToken))
            return Result.Fallo<Guid>(Error.Crear("ClienteDelegante.NombreDuplicado", "Ya existe una organización con este nombre."));

        // Un Cliente Delegante es una única empresa gestionada por la
        // consultora — vocabulario ClienteDirecto para él mismo (DDL-072: el
        // perfil es de cómo el tenant se ve a sí mismo, no de quién lo opera).
        var tenantCliente = new Tenant(request.NombreTenantCliente, PerfilVocabularioTenant.ClienteDirecto);

        // Ámbito explícito: la fila de ParametroSistema del tenant nuevo debe
        // sellarse contra SU PROPIO Id, no contra el tenant de origen de
        // quien ejecuta este Command — mismo mecanismo que
        // DelegacionDemoSeeder.AprovisionarTenantClienteAsync (Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md § 8.4).
        // Todo tenant necesita esta fila: ObtenerKpisDashboardQuery la lee
        // con SingleAsync() y falla si no existe.
        using (AmbitoTenantExplicito.Establecer(tenantCliente.Id))
        {
            // Los tres guardados firman el mismo Tenant: no hay cambio de identidad
            // RLS dentro de la conexión. La transacción revierte también el alta
            // si falla la delegación, la operación delegada o su primera cartera.
            var escrita = await transaccion.EjecutarAsync(async ct =>
            {
                tenantRepositorio.Agregar(tenantCliente);
                parametroSistemaRepositorio.Agregar(new ParametroSistema(UmbralAmbarDiasPorDefecto, UmbralRojoDiasPorDefecto));

                // Todo tenant nace con su operación raíz: es su derecho a operarse
                // a sí mismo y el ancla de sus carteras internas. Sin ella, el día
                // que este cliente internalice su gestión no habría dónde colgar la
                // cartera de su propio equipo.
                await asignacionesWriter.AsegurarOperacionRaizAsync(
                    tenantCliente.Id, tenantCliente.CreadoEnUtc, ct);

                await unitOfWork.SaveChangesAsync(ct);

                // Dentro del mismo ámbito, y no fuera: la AsignacionOperacion delegada
                // y su cartera son datos del Tenant propietario recién creado
                // (PropietarioTenantId = tenantCliente.Id), y la política WITH CHECK
                // de la tabla de Asignaciones de Operación exige que ese sea el
                // Tenant activo al guardar. Fuera del ámbito el Tenant activo sería el de origen de
                // quien ejecuta y RLS rechazaría la inserción. La autoridad sigue
                // siendo la concesión global validada arriba; el ámbito solo fija
                // dónde se escribe. DelegacionTenant y AsignacionOperadorDelegado no llevan
                // TenantId (Entity, no EntidadConTenant): el ámbito no las sella, pero sus
                // políticas exigen que el Tenant activo sea un extremo de la delegación.
                var delegacion = new DelegacionTenant(tenantOrigenId!.Value, tenantCliente.Id);
                delegacionRepositorio.Agregar(delegacion);

                // Guardado propio y antes de la asignación: el WITH CHECK de
                // AsignacionesOperadorDelegado busca la delegación, y sin clave foránea
                // entre las dos tablas EF no garantiza el orden de los INSERT de un
                // mismo guardado. Si la asignación fuera primero, RLS la rechazaría.
                await unitOfWork.SaveChangesAsync(ct);

                // Sin esto, la delegación quedaría creada pero inservible: nadie
                // podría operarla hasta un segundo paso manual que además hoy no
                // tiene UI propia (Delegaciones.razor solo revoca/reactiva).
                asignacionRepositorio.Agregar(new AsignacionOperadorDelegado(delegacion.Id, usuarioId.Value, RolInicialOperadorDelegado));

                // Doble escritura de la delegación y de su primer operador. Este
                // comando escribe por repositorios directos, sin pasar por los comandos
                // que sirven de fachada, así que necesita su propia llamada — es
                // justamente el camino que un inventario superficial habría dejado
                // fuera.
                // La operación se usa por instancia, no se vuelve a buscar: acaba de
                // añadirse al contexto y todavía no está guardada, así que una consulta
                // no la encontraría y la cartera se perdería en silencio.
                var operacion = await asignacionesWriter.AbrirOperacionDelegadaAsync(
                    tenantCliente.Id, tenantOrigenId.Value, delegacion.CreadoEnUtc, vigenciaHasta: null, ct);
                await asignacionesWriter.AbrirCarteraOperadorAsync(
                    operacion, usuarioId.Value, RolInicialOperadorDelegado, ct);

                await unitOfWork.SaveChangesAsync(ct);
                return Result.Exito();
            }, cancellationToken);
            if (escrita.EsFallido)
                return Result.Fallo<Guid>(escrita.Error);
        }

        return Result.Exito(tenantCliente.Id);
    }
}
