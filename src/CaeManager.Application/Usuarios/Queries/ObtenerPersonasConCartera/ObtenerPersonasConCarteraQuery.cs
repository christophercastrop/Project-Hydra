using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using MediatR;

namespace CaeManager.Application.Usuarios.Queries.ObtenerPersonasConCartera;

/// <summary>
/// Una persona del Operador CAE con cartera viva bajo una Asignación de Operación.
/// <paramref name="Rol"/> es el de su cartera (Gestor CAE o Coordinador CAE), que decide el
/// rótulo: «Gestor CAE principal» o «Coordinador CAE principal». <paramref name="VigenciaHasta"/>
/// solo la lleva una cartera de apoyo con fecha de fin, o la de un principal anterior a la regla que se lo
/// prohíbe (2026-12-25). <paramref name="Avatar"/> es la clave del
/// avatar que eligió esa persona (<see cref="CatalogoAvatares"/>), o <c>null</c> si no eligió:
/// quien la pinta muestra entonces sus iniciales.
/// </summary>
public record PersonaConCartera(Guid UsuarioId, string Nombre, string Rol, DateTime? VigenciaHasta, string? Avatar = null);

/// <summary>
/// Quién responde de un Tenant propietario bajo una Asignación de Operación: el principal —o
/// nadie, que es un estado válido— y las personas con cartera de apoyo. Principal y apoyo
/// tienen el mismo ámbito efectivo. <paramref name="NombreOperador"/> es el Operador CAE externo
/// (organización) de esa operación; solo lo lleva la lectura hecha desde el Tenant propietario
/// (<c>ObtenerOperadoresCaeDeMiTenantQuery</c>): a quien pregunta desde el Operador CAE no hace
/// falta decirle cuál es el suyo.
///
/// <para>
/// <paramref name="OutboundCerrado"/> dice si D3 deniega designar principal en una operación que no
/// lo tiene: es asumirla sin una baja previa, y no se puede con Outbound cerrado para su Tenant
/// beneficiario o para el Tenant de origen del Operador CAE externo (R1, DECISION_LOG 2026-11-20,
/// punto 5; <see cref="EscaladoDePrincipalDeCartera.BeneficiariosDondeSePuedeAsumirAsync"/>). Con
/// principal es siempre <c>false</c>: designar sustituye y sigue permitido. Solo lo calcula
/// <see cref="ObtenerPersonasConCarteraQuery"/>, la lectura del Operador CAE de la que sale el
/// diálogo que ofrece «Designar principal».
/// </para>
/// </summary>
public record CarterasDeOperacion(
    Guid AsignacionOperacionId, Guid TenantId, string NombreTenant,
    PersonaConCartera? Principal, IReadOnlyList<PersonaConCartera> Apoyos,
    string? NombreOperador = null, bool OutboundCerrado = false)
{
    /// <summary>
    /// Solo se ofrece «Designar principal» donde <c>DesignarGestorCaePrincipalCommand</c> lo
    /// permitiría por D3: con principal (sustitución) o, sin él, sin Outbound cerrado.
    /// </summary>
    public bool SePuedeDesignarPorOutbound => Principal is not null || !OutboundCerrado;
}

/// <summary>
/// Las personas con cartera viva en los Tenants que opera el Operador CAE de quien pregunta,
/// por Asignación de Operación (ADR-011 § 2.7, enmienda 2026-10-08): con
/// <paramref name="TenantId"/>, solo las de ese Tenant propietario; sin él, la unión de todos los
/// Tenants operados solo si se pide de forma explícita con <paramref name="TodosLosTenantsOperados"/>
/// (la usa <c>/usuarios</c> en «Asignar empresas»). Sin Tenant y sin esa marca, vacía: olvidar el
/// Tenant falla cerrado en vez de abrir la unión. Acotada al propio Operador
/// CAE: el Tenant de origen de la sesión, nunca un dato de la petición. Vacía si quien pregunta
/// no tiene, como rol efectivo de la sesión en el Tenant de origen, uno de los perfiles de la vía de
/// Operación (Administrador, Dirección CAE, Coordinador CAE, Consulta o Gestor CAE) que Identity
/// confirme sobre la cuenta activa del Operador CAE
/// (<see cref="EquipoDelOperadorCaeExterno.AlcanceDeLecturaAsync"/>); en particular, vacía para un usuario del propio Tenant propietario, cuya
/// lectura es <c>ObtenerOperadoresCaeDeMiTenantQuery</c>. Es lectura: quién puede cambiar el
/// principal lo decide <c>DesignarGestorCaePrincipalCommand</c>.
///
/// <para>
/// Recorte (Outbound; <see cref="EquipoDelOperadorCaeExterno.AlcanceDeLecturaAsync"/>): Administrador y
/// Dirección CAE ven todos los Tenants que opera su organización; Coordinador CAE y Consulta, los que
/// opera enteros (decisión de Chris del 2026-10-20: una Asignación de Operación del Tenant entero, nunca
/// una acotada); el Coordinador CAE, además, los de su cartera viva y los de la de los Gestores CAE de su
/// equipo; el Gestor CAE, solo los Tenants propietarios de su cartera viva, porque en Outbound la
/// Asignación de Cartera limita su autorización (DECISION_LOG 2026-11-30, «Solo Inbound»). Es lectura:
/// Consulta no designa principal (<c>DesignarGestorCaePrincipalCommand</c> no la admite). También con
/// <paramref name="TodosLosTenantsOperados"/>: la marca abre la unión, no el recorte. De cada Tenant
/// que alcanza se ven todas las personas con cartera viva, que es lo que pinta quién responde de él.
/// Sigue en la lista congelada de la red de lectura: la comprobación de <c>IAlcanceDatosService</c>
/// acota Clientes empresariales del Tenant activo, y aquí se acotan Tenants propietarios desde el de origen.
/// </para>
///
/// <para>
/// D3, R1 (DECISION_LOG 2026-11-20, punto 5): para las operaciones sin principal dice si Outbound
/// está cerrado (<see cref="CarterasDeOperacion.OutboundCerrado"/>), con la misma regla que el
/// comando, para que el diálogo no ofrezca «Designar principal» donde el comando lo deniega: la
/// visibilidad de la acción sigue su autorización real. El Tenant de origen se pregunta una vez y
/// cada Tenant beneficiario distinto otra, solo si hay operaciones sin principal.
/// </para>
/// </summary>
[AreaDelEncargo("Usuarios")]
public record ObtenerPersonasConCarteraQuery(Guid? TenantId = null, bool TodosLosTenantsOperados = false)
    : IRequest<IReadOnlyList<CarterasDeOperacion>>;

public class ObtenerPersonasConCarteraQueryHandler(
    ICurrentUserService currentUserService,
    IDirectorioUsuariosService directorioUsuarios,
    ICatalogoIncorporacionCartera catalogo,
    IOutboundCerradoTenantTec outboundCerrado,
    IDirectorioEquipoCoordinador equipoCoordinador,
    IOperacionesQueryContext operaciones,
    ITenantsQueryContext tenants)
    : IRequestHandler<ObtenerPersonasConCarteraQuery, IReadOnlyList<CarterasDeOperacion>>
{
    public async Task<IReadOnlyList<CarterasDeOperacion>> Handle(
        ObtenerPersonasConCarteraQuery request, CancellationToken cancellationToken)
    {
        // Sin Tenant propietario y sin pedir la unión, vacía: un llamador que olvida el Tenant no
        // recibe todos los Tenants operados y sus responsables.
        if (request.TenantId is null && !request.TodosLosTenantsOperados)
            return [];

        // Rol efectivo de la sesión en el Tenant de origen, confirmado en Identity, y su recorte por
        // cartera viva. Sin rol de negocio falla cerrado: Soporte TALVEG nunca es Operador CAE.
        var alcance = await EquipoDelOperadorCaeExterno.AlcanceDeLecturaAsync(
            request.TenantId, currentUserService, directorioUsuarios, catalogo, equipoCoordinador, operaciones, tenants,
            cancellationToken);
        if (alcance is null)
            return [];
        var origen = alcance.OrigenTenantId;

        using (AmbitoTenantExplicito.Establecer(origen))
        {
            var carteras = (await catalogo.ObtenerCarterasVivasAsync(origen, request.TenantId, cancellationToken))
                .Where(c => alcance.Alcanza(c.PropietarioTenantId))
                .ToList();
            if (carteras.Count == 0)
                return [];

            var usuarioIds = carteras.Select(c => c.UsuarioId).Distinct().ToList();
            var nombres = await directorioUsuarios.ObtenerNombresVisiblesAsync(usuarioIds, cancellationToken);
            var avatares = await directorioUsuarios.ObtenerAvataresVisiblesAsync(usuarioIds, cancellationToken);

            PersonaConCartera Persona(CarteraVivaDeOperacion c) =>
                new(c.UsuarioId, nombres.GetValueOrDefault(c.UsuarioId) ?? string.Empty, c.Rol, c.VigenciaHasta,
                    avatares.GetValueOrDefault(c.UsuarioId));

            var operaciones = carteras.GroupBy(c => c.AsignacionOperacionId).ToList();

            // D3, R1: la misma regla que el comando, solo para las operaciones sin principal.
            var abiertos = await EscaladoDePrincipalDeCartera.BeneficiariosDondeSePuedeAsumirAsync(
                outboundCerrado,
                operaciones.Where(g => !g.Any(c => c.EsPrincipal)).Select(g => g.First().PropietarioTenantId),
                origen, cancellationToken);

            return operaciones
                .Select(g =>
                {
                    var principal = g.Where(c => c.EsPrincipal).Select(Persona).FirstOrDefault();
                    return new CarterasDeOperacion(
                        g.Key, g.First().PropietarioTenantId, g.First().NombreTenant,
                        principal,
                        g.Where(c => !c.EsPrincipal).Select(Persona).OrderBy(p => p.Nombre).ToList(),
                        OutboundCerrado: principal is null && !abiertos.Contains(g.First().PropietarioTenantId));
                })
                .OrderBy(o => o.NombreTenant)
                .ToList();
        }
    }
}
