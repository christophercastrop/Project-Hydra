using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Commands.DesactivarDelegacionTenant;
using CaeManager.Application.Tenants.Commands.ReactivarDelegacionTenant;
using CaeManager.Application.Usuarios.Commands.AsignarCarteraGestorCae;
using CaeManager.Application.Usuarios.Commands.AsumirPrincipalDeOperacion;
using CaeManager.Application.Usuarios.Commands.CambiarActivacionUsuario;
using CaeManager.Application.Usuarios.Commands.DesignarGestorCaePrincipal;
using CaeManager.Application.Usuarios.Queries.ObtenerOperacionesSinPrincipal;
using CaeManager.Application.Usuarios.Queries.ObtenerOperadoresCaeDeMiTenant;
using CaeManager.Application.Usuarios.Queries.ObtenerPersonasConCartera;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Operaciones;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Identity;

/// <summary>
/// Designar al principal de una Asignación de Operación y el relevo automático al Coordinador CAE
/// (ADR-011 § 2.7, enmienda 2026-10-08) contra PostgreSQL real, autenticando como
/// <c>cae_app_runtime</c> (RLS siempre aplica), con la estrategia de reintento, los interceptores,
/// el catálogo, el candado de cartera y las lecturas de Identity de producción.
///
/// <para>
/// Lo que solo esta capa puede probar: que apagar y encender la marca en dos guardados no viola
/// el índice único parcial, que no es diferible; que la cartera que el relevo emite al Coordinador
/// CAE se escribe con el Tenant propietario como ámbito y le abre ese Tenant —y a nadie más—;
/// que las carteras de apoyo no se tocan; y que dos cambios de marca a la vez, por dos
/// conexiones, no dejan dos principales ni ninguno por error. No hay candado por operación: lo
/// que serializa es la versión de la cartera del principal actual y el índice único.
/// </para>
///
/// <para>
/// También la alerta «sin principal», el escalado y «Asumir» (punto 4 de la misma enmienda): que la
/// alerta solo enseña operaciones del propio Operador CAE; que la cartera que emiten el escalado y
/// «Asumir» lleva rol Coordinador CAE y el Tenant propietario como ámbito, aunque quien la reciba
/// sea Dirección CAE o Administrador; que quien asume abre el Tenant y antes no podía; y que dos
/// «Asumir» a la vez, por dos conexiones, dejan un solo principal.
/// </para>
/// </summary>
public class PrincipalDeCarteraBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();

    private readonly Tenant _operador = new("Operador CAE de prueba");
    private readonly Tenant _otroOperador = new("Otro Operador CAE de prueba");
    private readonly Tenant _beneficiario = new("Beneficiario con principal");
    private readonly Tenant _beneficiarioSinPrincipal = new("Beneficiario sin principal");
    private readonly Tenant _beneficiarioSinNadie = new("Beneficiario sin nadie asignado");
    private readonly Tenant _operadorUnipersonal = new("Operador CAE con un solo Administrador");
    private readonly Tenant _beneficiarioDelUnipersonal = new("Beneficiario del Operador CAE unipersonal");

    private readonly Guid _administrador = Guid.NewGuid();
    private readonly Guid _administradorAjeno = Guid.NewGuid();
    private readonly Guid _administradorDelPropietario = Guid.NewGuid(); // del Tenant propietario
    private readonly Guid _coordinador = Guid.NewGuid();
    private readonly Guid _otroCoordinador = Guid.NewGuid();
    private readonly Guid _coordinadorAjeno = Guid.NewGuid();
    private readonly Guid _gestorA = Guid.NewGuid(); // equipo de _coordinador; principal de _beneficiario
    private readonly Guid _gestorB = Guid.NewGuid(); // equipo de _coordinador; apoyo
    private readonly Guid _gestorC = Guid.NewGuid(); // equipo de _otroCoordinador; apoyo
    private readonly Guid _gestorSinCoordinador = Guid.NewGuid();
    private readonly Guid _direccion = Guid.NewGuid();
    private readonly Guid _administradorUnipersonal = Guid.NewGuid();
    private readonly Guid _gestorDelUnipersonal = Guid.NewGuid();
    private readonly Guid _administradorDelBeneficiario = Guid.NewGuid();

    private Guid _operacion;
    private Guid _operacionSinPrincipal;
    private Guid _delegacion;
    private Guid _operacionSinNadie;
    private Guid _operacionDelUnipersonal;

    public async Task InitializeAsync()
    {
        await using var contexto = ContextoPropietario(_operador.Id);
        await contexto.Database.MigrateAsync();

        var ahora = DateTime.UtcNow;
        _operador.HabilitarComoOperadorCaeExterno();
        contexto.Tenants.AddRange(_operador, _otroOperador, _beneficiario, _beneficiarioSinPrincipal,
            _beneficiarioSinNadie, _operadorUnipersonal, _beneficiarioDelUnipersonal);
        contexto.AsignacionesOperacion.Add(AsignacionOperacion.Raiz(_operador.Id, ServicioCae.Outbound, ahora.AddDays(-30), ahora));

        var roles = await contexto.Roles.AsNoTracking().ToDictionaryAsync(r => r.Name!, r => r.Id);

        void Cuenta(Guid id, Guid tenantId, string rol, Guid? coordinadorId = null)
        {
            contexto.Users.Add(new ApplicationUser
            {
                Id = id,
                TenantId = tenantId,
                UserName = $"{id:N}@caemanager.local",
                NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
                Email = $"{id:N}@caemanager.local",
                NormalizedEmail = $"{id:N}@CAEMANAGER.LOCAL",
                NombreCompleto = rol,
                EmailConfirmed = true,
                // Ya activadas: una cuenta sin contraseña ni login externo está pendiente y no puede ser destino.
                PasswordHash = "hash-de-prueba",
                SecurityStamp = Guid.NewGuid().ToString(),
                ConcurrencyStamp = Guid.NewGuid().ToString(),
                CoordinadorUsuarioId = coordinadorId,
            });
            contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = roles[rol] });
        }

        Cuenta(_administrador, _operador.Id, Roles.Administrador);
        Cuenta(_coordinador, _operador.Id, Roles.CoordinadorCae);
        Cuenta(_otroCoordinador, _operador.Id, Roles.CoordinadorCae);
        Cuenta(_gestorA, _operador.Id, Roles.GestorCae, _coordinador);
        Cuenta(_gestorB, _operador.Id, Roles.GestorCae, _coordinador);
        Cuenta(_gestorC, _operador.Id, Roles.GestorCae, _otroCoordinador);
        Cuenta(_gestorSinCoordinador, _operador.Id, Roles.GestorCae);
        Cuenta(_administradorAjeno, _otroOperador.Id, Roles.Administrador);
        Cuenta(_coordinadorAjeno, _otroOperador.Id, Roles.CoordinadorCae);
        Cuenta(_direccion, _operador.Id, Roles.DireccionCae);
        Cuenta(_administradorUnipersonal, _operadorUnipersonal.Id, Roles.Administrador);
        Cuenta(_gestorDelUnipersonal, _operadorUnipersonal.Id, Roles.GestorCae);
        Cuenta(_administradorDelBeneficiario, _beneficiarioDelUnipersonal.Id, Roles.Administrador);
        Cuenta(_administradorDelPropietario, _beneficiario.Id, Roles.Administrador);

        void Cartera(AsignacionOperacion operacion, DelegacionTenant vinculo, Guid gestor, bool principal)
        {
            var cartera = AsignacionCartera.Externa(operacion, gestor, Roles.GestorCae, AmbitoAsignacion.Universal, ahora, null, ahora);
            if (principal) cartera.DesignarPrincipal();
            contexto.AsignacionesCartera.Add(cartera);
            contexto.AsignacionesOperadorDelegadoConRevocadas.Add(new AsignacionOperadorDelegado(vinculo.Id, gestor, Roles.GestorCae));
        }

        (AsignacionOperacion, DelegacionTenant) Operacion(Tenant beneficiario, Tenant? operador = null)
        {
            var operacion = AsignacionOperacion.Externa(
                beneficiario.Id, (operador ?? _operador).Id, ServicioCae.Outbound, AmbitoAsignacion.Universal,
                vigenciaDesde: ahora.AddDays(-30), vigenciaHasta: null, ahora);
            var vinculo = new DelegacionTenant((operador ?? _operador).Id, beneficiario.Id);
            contexto.DelegacionesTenant.Add(vinculo);
            OperacionExternaAmparada.Agregar(contexto, operacion, vinculo);
            return (operacion, vinculo);
        }

        var (conPrincipal, vinculoConPrincipal) = Operacion(_beneficiario);
        Cartera(conPrincipal, vinculoConPrincipal, _gestorA, principal: true);
        Cartera(conPrincipal, vinculoConPrincipal, _gestorB, principal: false);
        Cartera(conPrincipal, vinculoConPrincipal, _gestorC, principal: false);
        _operacion = conPrincipal.Id;
        _delegacion = vinculoConPrincipal.Id;

        // Estado que deja una retirada sin Coordinador CAE de relevo: carteras vivas y nadie marcado.
        var (sinPrincipal, vinculoSinPrincipal) = Operacion(_beneficiarioSinPrincipal);
        Cartera(sinPrincipal, vinculoSinPrincipal, _gestorB, principal: false);
        Cartera(sinPrincipal, vinculoSinPrincipal, _gestorSinCoordinador, principal: false);
        _operacionSinPrincipal = sinPrincipal.Id;

        // Operación recién abierta: vigente y sin ninguna cartera. En _operador hay dos Coordinadores
        // CAE (nadie la recibe sola); en el unipersonal, un único Administrador y ningún otro elegible.
        _operacionSinNadie = Operacion(_beneficiarioSinNadie).Item1.Id;
        _operacionDelUnipersonal = Operacion(_beneficiarioDelUnipersonal, _operadorUnipersonal).Item1.Id;

        await contexto.SaveChangesAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    // ── Designar ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Designar_pasa_la_marca_en_dos_guardados_sin_violar_el_indice_unico_y_nadie_pierde_su_cartera()
    {
        (await Designar(_administrador, Roles.Administrador, _operador.Id, _operacion, _gestorB)).EsExitoso.Should().BeTrue();
        (await PrincipalesAsync(_operacion)).Should().Equal(_gestorB);

        // Y de vuelta, por un Coordinador CAE sobre su propio equipo: el cambio es repetible.
        var vuelta = await Designar(_coordinador, Roles.CoordinadorCae, _operador.Id, _operacion, _gestorA);
        vuelta.EsExitoso.Should().BeTrue(vuelta.EsFallido ? vuelta.Error.Codigo : null);
        (await PrincipalesAsync(_operacion)).Should().Equal(_gestorA);

        var vivas = await CarterasAsync(_operacion);
        vivas.Where(c => c.Estado == EstadoAsignacion.Vigente).Select(c => c.UsuarioId)
            .Should().BeEquivalentTo([_gestorA, _gestorB, _gestorC], "la marca no cambia el ámbito efectivo de nadie");
    }

    [Fact]
    public async Task El_rol_se_lee_en_Identity_y_la_operacion_de_otro_Operador_CAE_no_se_toca()
    {
        // El claim de la sesión dice Administrador; en Identity, sobre su Tenant de origen, es Gestor CAE.
        (await Designar(_gestorB, Roles.Administrador, _operador.Id, _operacion, _gestorB))
            .Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.SinAutoridad);

        // El Coordinador CAE alcanza la operación por la cartera de su equipo, pero no puede sustituir al principal actual.
        (await Designar(_otroCoordinador, Roles.CoordinadorCae, _operador.Id, _operacion, _gestorC))
            .Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.PrincipalActualFueraDelEquipo);

        // El Administrador de otro Operador CAE: RLS no le deja leer esas carteras.
        (await Designar(_administradorAjeno, Roles.Administrador, _otroOperador.Id, _operacion, _gestorB))
            .Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.DestinoSinCartera);

        (await PrincipalesAsync(_operacion)).Should().Equal(_gestorA);
    }

    [Fact]
    public async Task La_lectura_de_personas_con_cartera_es_solo_del_propio_Operador_CAE()
    {
        var propias = await Personas(_gestorB, Roles.GestorCae, _operador.Id, _beneficiario.Id);
        var operacion = propias.Should().ContainSingle().Subject;
        operacion.AsignacionOperacionId.Should().Be(_operacion);
        operacion.Principal!.UsuarioId.Should().Be(_gestorA);
        operacion.Apoyos.Select(a => a.UsuarioId).Should().BeEquivalentTo([_gestorB, _gestorC]);

        (await Personas(_administradorAjeno, Roles.Administrador, _otroOperador.Id, null)).Should().BeEmpty();
    }

    // ── Lectura desde el Tenant propietario (decisión 2026-10-09) ─────────

    /// <summary>
    /// El Administrador del Tenant propietario lee, bajo RLS y con su Tenant como activo, qué
    /// Operador CAE (organización) lo gestiona y qué Gestores CAE (personas) tienen Asignación de
    /// Cartera sobre SU Tenant, con nombre y avatar. De las demás carteras de ese mismo Operador
    /// CAE —sobre otros Tenants propietarios— no recibe nada.
    /// </summary>
    [Fact]
    public async Task El_Administrador_del_Tenant_propietario_lee_su_Operador_CAE_y_solo_los_Gestores_CAE_con_cartera_sobre_su_Tenant()
    {
        await PonerAvatarAsync(_gestorA, "buho-ambar");
        await PonerAvatarAsync(_gestorSinCoordinador, "zorro-azul"); // cartera solo sobre otro Tenant propietario

        // La lectura del Operador CAE le sale vacía (es el hueco que tenía la cabecera)...
        (await Personas(_administradorDelPropietario, Roles.Administrador, _beneficiario.Id, _beneficiario.Id))
            .Should().BeEmpty("control: por la consulta del Operador CAE este usuario no recibe nada");

        // ...y la del plano de Propiedad le responde.
        var operacion = (await OperadoresDeMiTenant(_administradorDelPropietario, Roles.Administrador, _beneficiario.Id))
            .Should().ContainSingle().Subject;

        operacion.AsignacionOperacionId.Should().Be(_operacion);
        operacion.TenantId.Should().Be(_beneficiario.Id);
        operacion.NombreOperador.Should().Be(_operador.Nombre);
        operacion.Principal!.UsuarioId.Should().Be(_gestorA);
        operacion.Principal.Nombre.Should().Be(Roles.GestorCae, "el fixture pone el rol como nombre: la cuenta de la otra organización se lee");
        operacion.Principal.Avatar.Should().Be("buho-ambar");
        operacion.Apoyos.Select(a => a.UsuarioId).Should().BeEquivalentTo([_gestorB, _gestorC]);
        operacion.Apoyos.Should().OnlyContain(a => a.Nombre == Roles.GestorCae && a.Avatar == null);
    }

    /// <summary>
    /// Una operación viva sin nadie asignado no desaparece: sale con su Operador CAE y sin Gestor
    /// CAE principal. Y cada Administrador lee solo lo de su Tenant propietario.
    /// </summary>
    [Fact]
    public async Task El_Administrador_de_otro_Tenant_propietario_lee_lo_suyo_y_nada_de_este()
    {
        var suya = (await OperadoresDeMiTenant(_administradorDelBeneficiario, Roles.Administrador, _beneficiarioDelUnipersonal.Id))
            .Should().ContainSingle().Subject;

        suya.AsignacionOperacionId.Should().Be(_operacionDelUnipersonal);
        suya.NombreOperador.Should().Be(_operadorUnipersonal.Nombre);
        suya.Principal.Should().BeNull();
        suya.Apoyos.Should().BeEmpty();

        // El Administrador de un Tenant sobre el que no opera nadie: vacío.
        (await OperadoresDeMiTenant(_administradorAjeno, Roles.Administrador, _otroOperador.Id)).Should().BeEmpty();
    }

    /// <summary>
    /// La frontera no es solo el filtro de la Query: desde la sesión de otro Tenant, la RLS de
    /// operaciones y carteras no deja leer las de este aunque se pregunte por él a propósito, y
    /// el directorio no resuelve ni el nombre ni el avatar de sus Gestores CAE.
    /// </summary>
    [Fact]
    public async Task Desde_la_sesion_de_otro_Tenant_ni_el_catalogo_ni_el_directorio_entregan_los_Gestores_CAE_de_este()
    {
        await PonerAvatarAsync(_gestorA, "buho-ambar");

        var (operaciones, nombres, avatares) = await EnArnes(
            _administradorDelBeneficiario, Roles.Administrador, _beneficiarioDelUnipersonal.Id,
            async (usuario, contexto, directorio, _) => (
                await new CatalogoIncorporacionCartera(contexto, usuario)
                    .ObtenerOperacionesExternasSobreTenantAsync(_beneficiario.Id, CancellationToken.None),
                await directorio.ObtenerNombresVisiblesAsync([_gestorA, _gestorB], CancellationToken.None),
                await directorio.ObtenerAvataresVisiblesAsync([_gestorA, _gestorB], CancellationToken.None)));

        operaciones.Should().BeEmpty();
        nombres.Should().BeEmpty();
        avatares.Should().BeEmpty();

        // Control positivo: lo mismo, desde la sesión del Tenant propietario, sí se lee.
        var (propias, nombresPropios, avataresPropios) = await EnArnes(
            _administradorDelPropietario, Roles.Administrador, _beneficiario.Id,
            async (usuario, contexto, directorio, _) => (
                await new CatalogoIncorporacionCartera(contexto, usuario)
                    .ObtenerOperacionesExternasSobreTenantAsync(_beneficiario.Id, CancellationToken.None),
                await directorio.ObtenerNombresVisiblesAsync([_gestorA, _gestorB], CancellationToken.None),
                await directorio.ObtenerAvataresVisiblesAsync([_gestorA, _gestorB], CancellationToken.None)));

        propias.Should().ContainSingle().Which.Carteras.Should().HaveCount(3);
        nombresPropios.Keys.Should().BeEquivalentTo([_gestorA, _gestorB]);
        avataresPropios.Should().ContainSingle().Which.Should().Be(new KeyValuePair<Guid, string>(_gestorA, "buho-ambar"));
    }

    /// <summary>
    /// El acotado por Tenant de <c>DirectorioUsuariosTenant.ObtenerAvataresVisiblesAsync</c>: del
    /// lote pedido solo vuelven las cuentas del Tenant activo y las de un Operador CAE externo
    /// asignadas a él. Un Gestor CAE del mismo Operador CAE con cartera solo sobre OTRO Tenant
    /// propietario, y una cuenta sin relación, no aparecen aunque tengan avatar.
    /// </summary>
    [Fact]
    public async Task Los_avatares_visibles_se_acotan_al_Tenant_activo_y_a_quien_tiene_cartera_sobre_el()
    {
        await PonerAvatarAsync(_administradorDelPropietario, "gato-verde");
        await PonerAvatarAsync(_gestorA, "buho-ambar");
        await PonerAvatarAsync(_gestorSinCoordinador, "zorro-azul");
        await PonerAvatarAsync(_administradorAjeno, "oso-rojo");
        Guid[] lote = [_administradorDelPropietario, _gestorA, _gestorB, _gestorSinCoordinador, _administradorAjeno];

        var desdeElPropietario = await EnArnes(_administradorDelPropietario, Roles.Administrador, _beneficiario.Id,
            (_, _, directorio, _) => directorio.ObtenerAvataresVisiblesAsync(lote, CancellationToken.None));

        desdeElPropietario.Should().BeEquivalentTo(new Dictionary<Guid, string>
        {
            [_administradorDelPropietario] = "gato-verde", // cuenta propia del Tenant activo
            [_gestorA] = "buho-ambar",                     // cartera viva sobre este Tenant
        }, "_gestorB no eligió avatar; _gestorSinCoordinador y _administradorAjeno no son visibles desde aquí");

        // El mismo lote desde el otro Tenant propietario de ese Operador CAE: cambia quién se ve.
        var desdeElOtro = await EnArnes(_administradorDelBeneficiario, Roles.Administrador, _beneficiarioDelUnipersonal.Id,
            (_, _, directorio, _) => directorio.ObtenerAvataresVisiblesAsync(lote, CancellationToken.None));

        desdeElOtro.Should().BeEmpty("ninguna de esas cuentas es de ese Tenant ni tiene cartera sobre él");

        // Y donde la RLS no basta: un Gestor CAE operando este Tenant tiene su Operador CAE como
        // Tenant de origen, así que la política de cuentas le deja leer a TODOS sus compañeros.
        // El acotado del directorio es lo único que deja fuera al que no tiene cartera aquí.
        var desdeElGestor = await EnArnes(_gestorB, Roles.GestorCae, _operador.Id, async (_, contexto, directorio, _) =>
        {
            using (AmbitoTenantExplicito.Establecer(_beneficiario.Id))
            {
                (await contexto.Users.AsNoTracking().AnyAsync(u => u.Id == _gestorSinCoordinador && u.Avatar != null))
                    .Should().BeTrue("control: la RLS sí le deja leer esa cuenta de su propio Operador CAE");
                return await directorio.ObtenerAvataresVisiblesAsync(lote, CancellationToken.None);
            }
        });

        desdeElGestor.Keys.Should().BeEquivalentTo([_administradorDelPropietario, _gestorA]);
    }

    /// <summary>
    /// Qué cuenta como «un Operador CAE externo gestiona mi Tenant» para la lectura del Tenant
    /// propietario: una operación Outbound con su delegación de Operador CAE externo activa. Una
    /// operación Inbound, o una cuya delegación se desactivó, no se anuncia.
    /// </summary>
    [Fact]
    public async Task La_lectura_del_Tenant_propietario_no_anuncia_una_operacion_Inbound_ni_una_con_la_delegacion_desactivada()
    {
        var conInbound = new Tenant("Propietario con operación Inbound");
        var conDelegacionDesactivada = new Tenant("Propietario con la delegación desactivada");
        var control = new Tenant("Propietario con operación Outbound viva");
        Guid operacionDeControl;
        await using (var contexto = ContextoPropietario(_operador.Id))
        {
            var ahora = DateTime.UtcNow;
            contexto.Tenants.AddRange(conInbound, conDelegacionDesactivada, control);

            DelegacionTenant Abrir(Tenant propietario, ServicioCae servicio, out Guid operacionId)
            {
                var operacion = AsignacionOperacion.Externa(
                    propietario.Id, _otroOperador.Id, servicio, AmbitoAsignacion.Universal,
                    vigenciaDesde: ahora.AddDays(-30), vigenciaHasta: null, ahora);
                var vinculo = new DelegacionTenant(_otroOperador.Id, propietario.Id);
                contexto.DelegacionesTenant.Add(vinculo);
                // Las tres nacen amparadas por su delegación (revisión puente de la ronda 5 de la PR #2237): sin
                // origen, el amparo las excluiría a todas por igual y ni el filtro de Servicio ni el de la delegación
                // desactivada quedarían aislados. Producción no da origen a una Inbound: aquí fija el filtro de
                // Servicio como defensa en profundidad.
                OperacionExternaAmparada.Agregar(contexto, operacion, vinculo);
                var cartera = AsignacionCartera.Externa(operacion, _coordinadorAjeno, Roles.CoordinadorCae, AmbitoAsignacion.Universal, ahora, null, ahora);
                cartera.DesignarPrincipal();
                contexto.AsignacionesCartera.Add(cartera);
                operacionId = operacion.Id;
                return vinculo;
            }

            Abrir(conInbound, ServicioCae.Inbound, out _);
            var aDesactivar = Abrir(conDelegacionDesactivada, ServicioCae.Outbound, out _).Id;
            Abrir(control, ServicioCae.Outbound, out operacionDeControl);
            await contexto.SaveChangesAsync();

            // Como la ranura anterior: solo escribe Activa, después de que la operación naciera amparada.
            (await contexto.DelegacionesTenant.IgnoreQueryFilters().Where(d => d.Id == aDesactivar)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Activa, false))).Should().Be(1);
        }

        Task<IReadOnlyList<OperacionExternaSobreTenant>> Leer(Tenant propietario) =>
            EnArnes(_administradorAjeno, Roles.Administrador, propietario.Id, (usuario, contexto, _, _) =>
                new CatalogoIncorporacionCartera(contexto, usuario)
                    .ObtenerOperacionesExternasSobreTenantAsync(propietario.Id, CancellationToken.None));

        var viva = (await Leer(control)).Should().ContainSingle("control: la misma siembra, Outbound y con delegación activa, sí se lee").Subject;
        viva.AsignacionOperacionId.Should().Be(operacionDeControl);
        viva.NombreOperador.Should().Be(_otroOperador.Nombre);
        viva.Carteras.Should().ContainSingle().Which.Should().Match<CarteraVivaDeOperacion>(
            c => c.UsuarioId == _coordinadorAjeno && c.EsPrincipal && c.Rol == Roles.CoordinadorCae);

        (await Leer(conInbound)).Should().BeEmpty("la operación es Inbound");
        (await Leer(conDelegacionDesactivada)).Should().BeEmpty("la delegación de Operador CAE externo está desactivada");
    }

    /// <summary>
    /// Guarda de no regresión: leer no concede. El Administrador del Tenant propietario, que
    /// ahora ve la cartera, sigue sin poder designar principal sobre ella. Lo frena lo mismo que
    /// antes de este cambio —el comando solo busca carteras del Operador CAE de quien lo pide, y
    /// el Tenant propietario no es Operador CAE de sí mismo—: ningún cambio de la lectura lo toca.
    /// </summary>
    [Fact]
    public async Task Leer_la_cartera_desde_el_Tenant_propietario_no_deja_designar_principal()
    {
        (await OperadoresDeMiTenant(_administradorDelPropietario, Roles.Administrador, _beneficiario.Id))
            .Should().ContainSingle("control: la lectura sí le responde");

        (await Designar(_administradorDelPropietario, Roles.Administrador, _beneficiario.Id, _operacion, _gestorB))
            .Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.DestinoSinCartera);
        (await PrincipalesAsync(_operacion)).Should().Equal(_gestorA);
    }

    // ── Relevo ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Retirar_la_cartera_principal_emite_al_Coordinador_CAE_una_cartera_que_le_abre_el_Tenant_y_no_toca_los_apoyos()
    {
        var apoyosAntes = (await CarterasAsync(_operacion)).Where(c => c.UsuarioId != _gestorA).ToDictionary(c => c.Id, c => c.Version);

        var resultado = await Retirar(_gestorA, _beneficiario);
        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : null);

        var carteras = await CarterasAsync(_operacion);
        carteras.Single(c => c.UsuarioId == _gestorA).Should().Match<AsignacionCartera>(
            c => c.Estado == EstadoAsignacion.Cerrada && !c.EsPrincipal);
        var emitida = carteras.Single(c => c.UsuarioId == _coordinador);
        emitida.EsPrincipal.Should().BeTrue();
        emitida.Rol.Should().Be(Roles.CoordinadorCae, "la Operación nunca concede roles de Propiedad");
        emitida.PropietarioTenantId.Should().Be(_beneficiario.Id, "se escribe con el Tenant propietario como ámbito");
        emitida.OperadorTenantId.Should().Be(_operador.Id);
        emitida.Estado.Should().Be(EstadoAsignacion.Vigente);
        emitida.AmbitoRelacionClienteId.Should().BeNull("cartera del Tenant entero");
        (await PrincipalesAsync(_operacion)).Should().Equal(_coordinador);

        carteras.Where(c => apoyosAntes.ContainsKey(c.Id)).ToDictionary(c => c.Id, c => c.Version)
            .Should().BeEquivalentTo(apoyosAntes, "las carteras de apoyo no se escriben");

        await using (var propietario = ContextoPropietario(_operador.Id))
        {
            (await propietario.AsignacionesOperadorDelegado.Where(a => a.UsuarioId == _coordinador).Select(a => a.Rol).ToListAsync())
                .Should().Equal(Roles.CoordinadorCae);
            (await RolesDeAsync(propietario, _coordinador)).Should().Equal(Roles.CoordinadorCae);
        }

        // El Coordinador CAE relevado abre el Tenant con rol de Coordinador CAE…
        (await Abre(_coordinador, Roles.CoordinadorCae, _operador.Id, _beneficiario.Id)).Should().Be((true, Roles.CoordinadorCae));
        // …como lo abre, sin cartera, cualquier Coordinador CAE de su Operador CAE (decisión Chris
        // 2026-10-20: la Asignación de Operación del Tenant entero basta), también donde no hubo relevo…
        (await Abre(_otroCoordinador, Roles.CoordinadorCae, _operador.Id, _beneficiario.Id)).Should().Be((true, Roles.CoordinadorCae));
        (await Abre(_coordinador, Roles.CoordinadorCae, _operador.Id, _beneficiarioSinPrincipal.Id)).Should().Be((true, Roles.CoordinadorCae));
        // …pero no el de otro Operador CAE.
        (await Abre(_coordinadorAjeno, Roles.CoordinadorCae, _otroOperador.Id, _beneficiario.Id)).Should().Be((false, null));
    }

    [Fact]
    public async Task Retirar_al_principal_sin_Coordinador_CAE_deja_la_operacion_sin_principal_y_sin_carteras_nuevas()
    {
        (await Designar(_administrador, Roles.Administrador, _operador.Id, _operacionSinPrincipal, _gestorSinCoordinador))
            .EsExitoso.Should().BeTrue("premisa: el principal es alguien sin Coordinador CAE");

        (await Retirar(_gestorSinCoordinador, _beneficiarioSinPrincipal)).EsExitoso.Should().BeTrue();

        (await PrincipalesAsync(_operacionSinPrincipal)).Should().BeEmpty();
        (await CarterasAsync(_operacionSinPrincipal)).Where(c => c.Estado == EstadoAsignacion.Vigente).Select(c => c.UsuarioId)
            .Should().Equal(_gestorB);
    }

    [Fact]
    public async Task Desactivar_al_principal_sin_destino_retira_su_cartera_y_releva_a_su_Coordinador_CAE()
    {
        var aviso = new AvisoSinGestorCaeAnotado();
        var resultado = await DesactivarAsync(_gestorA, destinoId: null, aviso, sinDestinoConfirmado: true);
        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : null);

        var carteras = await CarterasAsync(_operacion);
        carteras.Where(c => c.UsuarioId == _gestorA).Should().OnlyContain(
            c => c.Estado == EstadoAsignacion.Cerrada && !c.EsPrincipal,
            "decisión del 2026-11-14: nadie desactivado conserva una Asignación de Cartera vigente");
        carteras.Single(c => c.UsuarioId == _coordinador).Should().Match<AsignacionCartera>(
            c => c.EsPrincipal && c.Rol == Roles.CoordinadorCae && c.PropietarioTenantId == _beneficiario.Id);
        (await PrincipalesAsync(_operacion)).Should().Equal(_coordinador);
        (await PrincipalesAsync(_operacionSinPrincipal)).Should().BeEmpty("donde no era el principal no hay nada que relevar");
        aviso.Avisos.Should().BeEmpty(
            "el Tenant beneficiario sigue con _gestorB y _gestorC, que tienen su cartera entera y sin fecha de fin");
    }

    [Fact]
    public async Task Desactivar_sin_decision_con_cartera_no_desactiva_ni_retira()
    {
        var resultado = await DesactivarAsync(_gestorA, destinoId: null, new AvisoSinGestorCaeAnotado());

        resultado.Error.Codigo.Should().Be(CambiarActivacionUsuarioCommandHandler.DecisionDeCarteraRequerida.Codigo);
        (await CarterasAsync(_operacion)).Single(c => c.UsuarioId == _gestorA).Should().Match<AsignacionCartera>(
            c => c.Estado == EstadoAsignacion.Vigente && c.EsPrincipal);
        (await CuentaActivaAsync(_gestorA)).Should().BeTrue("la desactivación se deshace con la transacción");
    }

    [Fact]
    public async Task Desactivar_con_un_destino_sin_cartera_previa_le_abre_una_cartera_nueva_que_nace_principal()
    {
        var aviso = new AvisoSinGestorCaeAnotado();
        var resultado = await DesactivarAsync(_gestorA, destinoId: _gestorSinCoordinador, aviso);
        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : null);

        var carteras = await CarterasAsync(_operacion);
        carteras.Where(c => c.UsuarioId == _gestorA).Should().OnlyContain(c => c.Estado == EstadoAsignacion.Cerrada);
        carteras.Where(c => c.UsuarioId == _gestorSinCoordinador).Should().ContainSingle().Which.Should().Match<AsignacionCartera>(
            c => c.Estado == EstadoAsignacion.Vigente && c.EsPrincipal && c.Rol == Roles.GestorCae && c.VigenciaHasta == null,
            "cerrar y abrir otra: la cartera nueva del destino nace principal porque la del desactivado ya apagó la marca");
        (await PrincipalesAsync(_operacion)).Should().Equal(_gestorSinCoordinador);
        aviso.Avisos.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_destino_solo_apoyaba_con_fecha_de_fin_la_retirada_ya_hecha_se_deshace_entera()
    {
        // _gestorB tiene los dos Tenants beneficiarios; _gestorC, el primero entero y el segundo con fecha de fin.
        // Se retiran las dos carteras de _gestorB, la primera se reutiliza y la segunda falla: todo vuelve atrás.
        await using (var propietario = ContextoPropietario(_beneficiarioSinPrincipal.Id))
        {
            var operacion = await propietario.AsignacionesOperacion.SingleAsync(o => o.Id == _operacionSinPrincipal);
            var ahora = DateTime.UtcNow;
            propietario.AsignacionesCartera.Add(AsignacionCartera.Externa(
                operacion, _gestorC, Roles.GestorCae, AmbitoAsignacion.Universal, ahora, ahora.AddDays(10), ahora));
            await propietario.SaveChangesAsync();
        }

        var resultado = await DesactivarAsync(_gestorB, destinoId: _gestorC, new AvisoSinGestorCaeAnotado());

        resultado.Error.Codigo.Should().Be(CambiarActivacionUsuarioCommandHandler.DestinoConCarteraIncompleta.Codigo);
        (await CarterasAsync(_operacion)).Single(c => c.UsuarioId == _gestorB).Estado.Should().Be(EstadoAsignacion.Vigente);
        (await CarterasAsync(_operacionSinPrincipal)).Single(c => c.UsuarioId == _gestorB).Estado.Should().Be(EstadoAsignacion.Vigente);
        (await CarterasAsync(_operacionSinPrincipal)).Where(c => c.UsuarioId == _gestorC).Should().ContainSingle(
            "no se le abrió ninguna cartera nueva al destino");
        (await CuentaActivaAsync(_gestorB)).Should().BeTrue();
    }

    private async Task<bool> CuentaActivaAsync(Guid usuarioId)
    {
        await using var contexto = ContextoPropietario(_operador.Id);
        var bloqueo = await contexto.Users.AsNoTracking().Where(u => u.Id == usuarioId).Select(u => u.LockoutEnd).SingleAsync();
        return !ApplicationUser.BloqueoDesactivaLaCuenta(bloqueo, DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Desactivar_al_principal_con_destino_pasa_cartera_y_marca_al_destino_sin_aviso()
    {
        var aviso = new AvisoSinGestorCaeAnotado();
        var resultado = await DesactivarAsync(_gestorA, destinoId: _gestorB, aviso);
        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : null);

        var carteras = await CarterasAsync(_operacion);
        carteras.Where(c => c.UsuarioId == _gestorA).Should().OnlyContain(c => c.Estado == EstadoAsignacion.Cerrada);
        carteras.Where(c => c.UsuarioId == _gestorB && c.Estado == EstadoAsignacion.Vigente).Should().ContainSingle()
            .Which.EsPrincipal.Should().BeTrue("la marca va con la cartera reasignada, no al Coordinador CAE");
        (await PrincipalesAsync(_operacion)).Should().Equal(_gestorB);
        aviso.Avisos.Where(a => a.SinGestorCae.Any(t => t.PropietarioTenantId == _beneficiario.Id))
            .Should().BeEmpty("el Tenant beneficiario no se quedó sin Gestor CAE");
    }

    private Task<Result> DesactivarAsync(
        Guid usuarioId, Guid? destinoId, AvisoSinGestorCaeAnotado aviso, bool sinDestinoConfirmado = false) =>
        EnArnes(_administrador, Roles.Administrador, _operador.Id, (usuario, contexto, directorio, sp) =>
        {
            var cuentas = new GestionCuentasUsuarioIdentity(
                sp.GetRequiredService<UserManager<ApplicationUser>>(), sp.GetRequiredService<PuertaAccesoDatos>(), directorio, contexto);
            return new CambiarActivacionUsuarioCommandHandler(
                    cuentas, usuario, sp.GetRequiredService<ITenantActual>(),
                    new TransaccionDeComando(contexto), new BloqueoCarteraUsuario(contexto),
                    new CatalogoIncorporacionCartera(contexto, usuario), directorio, directorio,
                    new AdministradoresDelTenant(contexto, directorio), aviso, CaeManager.IntegrationTests.OutboundTenantTecAbierto.Instancia, new CaeManager.Infrastructure.Operaciones.ResponsabilidadInbound(contexto))
                .Handle(new CambiarActivacionUsuarioCommand(usuarioId, Activar: false, destinoId, sinDestinoConfirmado), CancellationToken.None);
        });

    // ── Alerta, escalado y «Asumir» (I5) ────────────────────────────────────

    [Fact]
    public async Task La_alerta_sin_principal_solo_ensena_operaciones_del_propio_Operador_CAE()
    {
        var alerta = await Alerta(_direccion, Roles.DireccionCae, _operador.Id);

        alerta.LaVe.Should().BeTrue();
        alerta.Operaciones.Select(o => (o.AsignacionOperacionId, o.Situacion, o.PersonasAsignadas)).Should().BeEquivalentTo(new[]
        {
            (_operacionSinNadie, SituacionDePrincipal.SinNadieAsignado, 0),
            (_operacionSinPrincipal, SituacionDePrincipal.ConPersonasSinPrincipal, 2),
        }, "la operación con un Gestor CAE principal no está en la alerta, ni la del otro Operador CAE");

        // El Administrador de otro Operador CAE la ve, vacía: RLS no le enseña estas operaciones.
        var ajena = await Alerta(_administradorAjeno, Roles.Administrador, _otroOperador.Id);
        ajena.LaVe.Should().BeTrue();
        ajena.Operaciones.Should().BeEmpty();

        // El claim dice Administrador; en Identity es Gestor CAE: no la ve.
        (await Alerta(_gestorB, Roles.Administrador, _operador.Id)).LaVe.Should().BeFalse();

        // Y al revés (decisión P7, OWASP ASVS 4.0.3 V4.1.3 y V4.2.1): la sesión es de Gestor CAE y la
        // cuenta es Coordinador CAE en Identity: manda la sesión, no la ve.
        (await Alerta(_coordinador, Roles.GestorCae, _operador.Id)).Should().Be(AlertaDePrincipal.Ninguna);
    }

    [Fact]
    public async Task Quien_asume_recibe_una_cartera_de_Coordinador_CAE_con_el_Tenant_propietario_como_ambito_y_abre_el_Tenant()
    {
        (await Abre(_direccion, Roles.DireccionCae, _operador.Id, _beneficiarioSinNadie.Id)).Should().Be((true, Roles.DireccionCae),
            "decisión Chris 2026-10-20: Dirección CAE abre sin cartera los Tenants de la operación de su organización");

        var resultado = await Asumir(_direccion, Roles.DireccionCae, _operador.Id, _operacionSinNadie);
        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : null);

        var emitida = (await CarterasAsync(_operacionSinNadie)).Should().ContainSingle().Subject;
        emitida.UsuarioId.Should().Be(_direccion);
        emitida.EsPrincipal.Should().BeTrue();
        emitida.Rol.Should().Be(Roles.CoordinadorCae, "la Operación nunca concede roles de Propiedad, aunque quien asume sea Dirección CAE");
        emitida.PropietarioTenantId.Should().Be(_beneficiarioSinNadie.Id, "se escribe con el Tenant propietario como ámbito");
        emitida.OperadorTenantId.Should().Be(_operador.Id);
        emitida.Estado.Should().Be(EstadoAsignacion.Vigente);
        emitida.AmbitoRelacionClienteId.Should().BeNull("cartera del Tenant entero");

        await using (var propietario = ContextoPropietario(_operador.Id))
        {
            (await propietario.AsignacionesOperadorDelegado.Where(a => a.UsuarioId == _direccion).Select(a => a.Rol).ToListAsync())
                .Should().Equal(Roles.CoordinadorCae);
            (await RolesDeAsync(propietario, _direccion)).Should().Equal([Roles.DireccionCae], "su rol en su organización no cambia");
        }

        // El rol efectivo sigue siendo su perfil de origen: el de la cartera ya no decide.
        (await Abre(_direccion, Roles.DireccionCae, _operador.Id, _beneficiarioSinNadie.Id)).Should().Be((true, Roles.DireccionCae));
        (await Abre(_direccion, Roles.DireccionCae, _operador.Id, _beneficiarioSinPrincipal.Id)).Should().Be((true, Roles.DireccionCae));
        (await Abre(_coordinador, Roles.CoordinadorCae, _operador.Id, _beneficiarioSinNadie.Id)).Should().Be((true, Roles.CoordinadorCae));
        // El Administrador de otro Operador CAE no lo abre.
        (await Abre(_administradorAjeno, Roles.Administrador, _otroOperador.Id, _beneficiarioSinNadie.Id)).Should().Be((false, null));

        (await Alerta(_direccion, Roles.DireccionCae, _operador.Id)).Operaciones
            .Single(o => o.AsignacionOperacionId == _operacionSinNadie)
            .Should().Match<OperacionEnAlertaDePrincipal>(o => o.Situacion == SituacionDePrincipal.CoordinadorCaePrincipal
                                                               && o.EsDeQuienConsulta && !o.SePuedeAsumir);
    }

    [Fact]
    public async Task Asumir_con_carteras_de_apoyo_vivas_no_las_toca()
    {
        var apoyosAntes = (await CarterasAsync(_operacionSinPrincipal)).ToDictionary(c => c.Id, c => c.Version);

        (await Asumir(_coordinador, Roles.CoordinadorCae, _operador.Id, _operacionSinPrincipal)).EsExitoso.Should().BeTrue();

        (await PrincipalesAsync(_operacionSinPrincipal)).Should().Equal(_coordinador);
        (await CarterasAsync(_operacionSinPrincipal)).Where(c => apoyosAntes.ContainsKey(c.Id)).ToDictionary(c => c.Id, c => c.Version)
            .Should().BeEquivalentTo(apoyosAntes, "las carteras de apoyo no se escriben");
    }

    [Fact]
    public async Task No_asumen_un_Gestor_CAE_ni_otro_Operador_CAE_ni_nadie_sobre_una_operacion_con_principal()
    {
        // El claim dice Administrador; en Identity, sobre su Tenant de origen, es Gestor CAE.
        (await Asumir(_gestorB, Roles.Administrador, _operador.Id, _operacionSinNadie))
            .Error.Should().Be(AsumirPrincipalDeOperacionCommandHandler.SinAutoridad);

        // La sesión es de Gestor CAE; la cuenta es Coordinador CAE en Identity: manda la sesión (P7).
        (await Asumir(_coordinador, Roles.GestorCae, _operador.Id, _operacionSinNadie))
            .Error.Should().Be(AsumirPrincipalDeOperacionCommandHandler.SinAutoridad);

        // El Administrador de otro Operador CAE: esa operación no está entre las suyas.
        (await Asumir(_administradorAjeno, Roles.Administrador, _otroOperador.Id, _operacionSinNadie))
            .Error.Should().Be(AsumirPrincipalDeOperacionCommandHandler.OperacionNoEncontrada);

        (await Asumir(_administrador, Roles.Administrador, _operador.Id, _operacion))
            .Error.Should().Be(AsumirPrincipalDeOperacionCommandHandler.YaTienePrincipal);

        (await CarterasAsync(_operacionSinNadie)).Should().BeEmpty();
        (await PrincipalesAsync(_operacion)).Should().Equal(_gestorA);
    }

    [Fact]
    public async Task Dos_Asumir_a_la_vez_por_dos_conexiones_dejan_un_solo_principal()
    {
        // La primera ya guardó su cartera principal y aún no ha confirmado.
        var enPausa = new Pausa("despues:guardar");
        var primera = Asumir(_coordinador, Roles.CoordinadorCae, _operador.Id, _operacionSinNadie, enPausa);
        await enPausa.Alcanzada;

        // La segunda no ve esa cartera sin confirmar: solo el índice único la detiene.
        var segunda = Asumir(_direccion, Roles.DireccionCae, _operador.Id, _operacionSinNadie);
        (await Task.WhenAny(segunda, Task.Delay(TimeSpan.FromSeconds(3)))).Should().NotBeSameAs(segunda,
            "la segunda escribe el mismo hueco del índice único y tiene que esperar a la primera");

        enPausa.Soltar();
        (await primera).EsExitoso.Should().BeTrue();
        (await segunda).Error.Should().Be(AsumirPrincipalDeOperacionCommandHandler.CambioMientrasDecidias);
        (await PrincipalesAsync(_operacionSinNadie)).Should().Equal(_coordinador);
        (await CarterasAsync(_operacionSinNadie)).Select(c => c.UsuarioId).Should().Equal([_coordinador], "quien pierde no deja cartera");
    }

    [Fact]
    public async Task Asumir_contra_el_escalado_por_dos_conexiones_deja_un_solo_principal()
    {
        // «Asumir» ya guardó la cartera principal y aún no ha confirmado.
        var enPausa = new Pausa("despues:guardar");
        var asumir = Asumir(_administradorUnipersonal, Roles.Administrador, _operadorUnipersonal.Id, _operacionDelUnipersonal, enPausa);
        await enPausa.Alcanzada;

        // El escalado, por otra conexión, no ve esa cartera sin confirmar y emite la suya.
        var escalado = EnArnes(_administradorUnipersonal, Roles.Administrador, _operadorUnipersonal.Id,
            (usuario, contexto, directorio, _) => new TransaccionDeComando(contexto).EjecutarAsync(async ct =>
            {
                var operacion = await contexto.AsignacionesOperacion.SingleAsync(o => o.Id == _operacionDelUnipersonal, ct);
                var automatica = new AsignacionAutomaticaDePrincipal(
                    new CatalogoIncorporacionCartera(contexto, usuario), directorio, new BloqueoCarteraUsuario(contexto),
                    CaeManager.IntegrationTests.OutboundTenantTecAbierto.Instancia);
                return await automatica.AlAbrirOperacionAsync(operacion, ct) ? Result.Exito() : Result.Fallo(Error.Crear("Test.Carrera", "carrera"));
            }));
        (await Task.WhenAny(escalado, Task.Delay(TimeSpan.FromSeconds(3)))).Should().NotBeSameAs(escalado,
            "el escalado escribe el mismo hueco del índice único y tiene que esperar a «Asumir»");

        enPausa.Soltar();
        (await asumir).EsExitoso.Should().BeTrue();
        (await escalado).Error.Codigo.Should().Be("Test.Carrera", "el hecho que disparó el escalado falla entero");
        (await CarterasAsync(_operacionDelUnipersonal)).Should().ContainSingle()
            .Which.Should().Match<AsignacionCartera>(c => c.UsuarioId == _administradorUnipersonal && c.EsPrincipal);
    }

    [Fact]
    public async Task Al_abrirse_la_operacion_desde_la_sesion_del_Operador_CAE_la_recibe_su_unico_elegible()
    {
        // Como CrearTenantPropietarioDeOperadorCaeExternoCommand: quien ejecuta es el Administrador
        // del Operador CAE, con su Tenant como activo y como origen.
        var asignada = await EnArnes(_administradorUnipersonal, Roles.Administrador, _operadorUnipersonal.Id,
            (usuario, contexto, directorio, _) => new TransaccionDeComando(contexto).EjecutarAsync(async ct =>
            {
                var operacion = await contexto.AsignacionesOperacion.SingleAsync(o => o.Id == _operacionDelUnipersonal, ct);
                var automatica = new AsignacionAutomaticaDePrincipal(
                    new CatalogoIncorporacionCartera(contexto, usuario), directorio, new BloqueoCarteraUsuario(contexto),
                    CaeManager.IntegrationTests.OutboundTenantTecAbierto.Instancia);
                return await automatica.AlAbrirOperacionAsync(operacion, ct) ? Result.Exito() : Result.Fallo(Error.Crear("Test.Carrera", "carrera"));
            }));
        asignada.EsExitoso.Should().BeTrue(asignada.EsFallido ? asignada.Error.Codigo : null);

        var emitida = (await CarterasAsync(_operacionDelUnipersonal)).Should().ContainSingle().Subject;
        emitida.Should().Match<AsignacionCartera>(c => c.UsuarioId == _administradorUnipersonal && c.EsPrincipal
            && c.Rol == Roles.CoordinadorCae && c.PropietarioTenantId == _beneficiarioDelUnipersonal.Id
            && c.OperadorTenantId == _operadorUnipersonal.Id && c.Estado == EstadoAsignacion.Vigente);
        // Decisión Chris 2026-10-20: el rol efectivo es su perfil de origen, no el de la cartera emitida.
        (await Abre(_administradorUnipersonal, Roles.Administrador, _operadorUnipersonal.Id, _beneficiarioDelUnipersonal.Id))
            .Should().Be((true, Roles.Administrador));
    }

    [Fact]
    public async Task Desde_la_sesion_del_Tenant_propietario_las_cuentas_del_Operador_CAE_no_se_leen_y_la_operacion_abierta_queda_sin_asignar()
    {
        // Como CrearDelegacionTenantCommand: quien ejecuta es el Administrador del Tenant propietario,
        // con su Tenant como activo y como origen; el Operador CAE es otro Tenant. La RLS de cuentas
        // no le deja ver las del Operador CAE, así que el escalado no encuentra a nadie y no asigna:
        // la operación queda en la alerta del Operador CAE, cuyo único elegible la toma con «Asumir».
        IReadOnlyList<Guid> cuentasVistas = [];
        var asignada = await EnArnes(_administradorDelBeneficiario, Roles.Administrador, _beneficiarioDelUnipersonal.Id,
            (usuario, contexto, directorio, _) => new TransaccionDeComando(contexto).EjecutarAsync(async ct =>
            {
                var operacion = await contexto.AsignacionesOperacion.SingleAsync(o => o.Id == _operacionDelUnipersonal, ct);
                using (AmbitoTenantExplicito.Establecer(_operadorUnipersonal.Id))
                    cuentasVistas = await directorio.ObtenerCuentasActivasConRolAsync(_operadorUnipersonal.Id, Roles.Administrador, ct);
                var automatica = new AsignacionAutomaticaDePrincipal(
                    new CatalogoIncorporacionCartera(contexto, usuario), directorio, new BloqueoCarteraUsuario(contexto),
                    CaeManager.IntegrationTests.OutboundTenantTecAbierto.Instancia);
                return await automatica.AlAbrirOperacionAsync(operacion, ct) ? Result.Exito() : Result.Fallo(Error.Crear("Test.Carrera", "carrera"));
            }));

        asignada.EsExitoso.Should().BeTrue(asignada.EsFallido ? asignada.Error.Codigo : null);
        cuentasVistas.Should().BeEmpty("el Tenant propietario no lee las cuentas de su Operador CAE");
        (await CarterasAsync(_operacionDelUnipersonal)).Should().BeEmpty();

        // El único elegible del Operador CAE la ve en su alerta y la asume.
        (await Alerta(_administradorUnipersonal, Roles.Administrador, _operadorUnipersonal.Id)).SinPrincipal
            .Should().Contain(o => o.AsignacionOperacionId == _operacionDelUnipersonal);
        (await Asumir(_administradorUnipersonal, Roles.Administrador, _operadorUnipersonal.Id, _operacionDelUnipersonal))
            .EsExitoso.Should().BeTrue();
        (await PrincipalesAsync(_operacionDelUnipersonal)).Should().Equal(_administradorUnipersonal);
    }

    [Fact]
    public async Task Con_varios_Coordinadores_CAE_la_operacion_abierta_no_se_asigna_a_nadie()
    {
        var asignada = await EnArnes(_administrador, Roles.Administrador, _operador.Id,
            (usuario, contexto, directorio, _) => new TransaccionDeComando(contexto).EjecutarAsync(async ct =>
            {
                var operacion = await contexto.AsignacionesOperacion.SingleAsync(o => o.Id == _operacionSinNadie, ct);
                var automatica = new AsignacionAutomaticaDePrincipal(
                    new CatalogoIncorporacionCartera(contexto, usuario), directorio, new BloqueoCarteraUsuario(contexto),
                    CaeManager.IntegrationTests.OutboundTenantTecAbierto.Instancia);
                return await automatica.AlAbrirOperacionAsync(operacion, ct) ? Result.Exito() : Result.Fallo(Error.Crear("Test.Carrera", "carrera"));
            }));

        asignada.EsExitoso.Should().BeTrue();
        (await CarterasAsync(_operacionSinNadie)).Should().BeEmpty("con varias personas en el primer perfil decide una con «Asumir»");
    }

    [Fact]
    public async Task El_primer_usuario_elegible_recibe_las_operaciones_sin_principal_de_su_Operador_CAE_y_un_Gestor_CAE_no()
    {
        Task<Result> AlPrimerElegible(Guid cuenta) =>
            EnArnes(_administradorUnipersonal, Roles.Administrador, _operadorUnipersonal.Id,
                (usuario, contexto, directorio, _) => new TransaccionDeComando(contexto).EjecutarAsync(async ct =>
                {
                    var automatica = new AsignacionAutomaticaDePrincipal(
                        new CatalogoIncorporacionCartera(contexto, usuario), directorio, new BloqueoCarteraUsuario(contexto),
                    CaeManager.IntegrationTests.OutboundTenantTecAbierto.Instancia);
                    return await automatica.AlPrimerElegibleAsync(cuenta, _operadorUnipersonal.Id, ct)
                        ? Result.Exito()
                        : Result.Fallo(Error.Crear("Test.Carrera", "carrera"));
                }));

        (await AlPrimerElegible(_gestorDelUnipersonal)).EsExitoso.Should().BeTrue();
        (await CarterasAsync(_operacionDelUnipersonal)).Should().BeEmpty("un Gestor CAE no es elegible");

        (await AlPrimerElegible(_administradorUnipersonal)).EsExitoso.Should().BeTrue();
        (await CarterasAsync(_operacionDelUnipersonal)).Should().ContainSingle()
            .Which.Should().Match<AsignacionCartera>(c => c.UsuarioId == _administradorUnipersonal && c.EsPrincipal
                && c.Rol == Roles.CoordinadorCae && c.PropietarioTenantId == _beneficiarioDelUnipersonal.Id);
    }

    // ── Dos conexiones ────────────────────────────────────────────────────

    [Fact]
    public async Task El_relevo_espera_a_la_desactivacion_en_curso_del_Coordinador_CAE_y_no_le_pasa_la_marca()
    {
        // Revisión Codex de I2. Otro circuito está desactivando al Coordinador CAE: tiene el candado
        // exclusivo de cartera de esa cuenta y aún no ha confirmado.
        await using var otro = ContextoPropietario(_operador.Id);
        await using var desactivacion = await otro.Database.BeginTransactionAsync();
        await new BloqueoCarteraUsuario(otro).BloquearExclusivoAsync(_coordinador);

        var retirar = Retirar(_gestorA, _beneficiario);
        (await Task.WhenAny(retirar, Task.Delay(TimeSpan.FromSeconds(3)))).Should().NotBeSameAs(retirar,
            "el relevo no decide sobre una cuenta que se está desactivando: espera a que termine");

        await otro.Users.Where(u => u.Id == _coordinador)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.LockoutEnd, DateTimeOffset.UtcNow.AddYears(100)));
        await desactivacion.CommitAsync();

        (await retirar).EsExitoso.Should().BeTrue();
        // La marca no va a una cuenta desactivada. Sin relevo se escala (D-7): queda un solo Coordinador CAE activo.
        (await PrincipalesAsync(_operacion)).Should().Equal(_otroCoordinador);
        (await CarterasAsync(_operacion)).Select(c => c.UsuarioId).Should().NotContain(_coordinador);
    }

    [Fact]
    public async Task Una_designacion_que_decidio_antes_de_un_relevo_falla_y_queda_el_principal_del_relevo()
    {
        var enPausa = new Pausa("antes:apagar");
        var designar = Designar(_administrador, Roles.Administrador, _operador.Id, _operacion, _gestorB, enPausa);
        await enPausa.Alcanzada;

        // Por otra conexión: se retira la cartera del principal y el relevo marca a su Coordinador CAE.
        (await Retirar(_gestorA, _beneficiario)).EsExitoso.Should().BeTrue();

        enPausa.Soltar();
        (await designar).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.CambioMientrasDecidias);
        (await PrincipalesAsync(_operacion)).Should().Equal(_coordinador);
    }

    [Fact]
    public async Task Dos_designaciones_a_la_vez_se_serializan_por_la_cartera_del_principal_actual_y_gana_una_sola()
    {
        // La primera ya apagó y guardó la marca del principal actual; aún no ha encendido la nueva.
        var enPausa = new Pausa("antes:encender");
        var primera = Designar(_administrador, Roles.Administrador, _operador.Id, _operacion, _gestorB, enPausa);
        await enPausa.Alcanzada;

        var segunda = Designar(_administrador, Roles.Administrador, _operador.Id, _operacion, _gestorC);
        (await Task.WhenAny(segunda, Task.Delay(TimeSpan.FromSeconds(3)))).Should().NotBeSameAs(segunda,
            "la segunda escribe la misma cartera y tiene que esperar a la primera");

        enPausa.Soltar();
        (await primera).EsExitoso.Should().BeTrue();
        (await segunda).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.CambioMientrasDecidias);
        (await PrincipalesAsync(_operacion)).Should().Equal(_gestorB);
    }

    [Fact]
    public async Task Un_relevo_espera_a_la_designacion_en_curso_y_no_deja_dos_principales_ni_ninguno()
    {
        var enPausa = new Pausa("antes:encender");
        var designar = Designar(_administrador, Roles.Administrador, _operador.Id, _operacion, _gestorB, enPausa);
        await enPausa.Alcanzada;

        // Retirar la cartera de quien era el principal al decidir: escribe la misma fila.
        var retirar = Retirar(_gestorA, _beneficiario);
        (await Task.WhenAny(retirar, Task.Delay(TimeSpan.FromSeconds(3)))).Should().NotBeSameAs(retirar);

        enPausa.Soltar();
        (await designar).EsExitoso.Should().BeTrue();
        await retirar; // gane o pierda la retirada, la marca es una y está viva
        var principal = (await PrincipalesAsync(_operacion)).Should().ContainSingle().Subject;
        principal.Should().Be(_gestorB, "la retirada llegó después: su cartera ya no era la principal y no hay relevo");
    }

    [Fact]
    public async Task Una_designacion_contra_una_emision_sin_confirmar_choca_con_el_indice_unico_y_queda_un_solo_principal()
    {
        // Emisión en curso: la cartera nueva nace principal (no había ninguno) y aún no se ha confirmado.
        var enPausa = new Pausa("despues:guardar");
        var emitir = EnArnes(_administrador, Roles.Administrador, _operador.Id, (usuario, contexto, directorio, _) =>
            new AsignarCarteraGestorCaeCommandHandler(
                    usuario, directorio, directorio, new CatalogoConPausa(new CatalogoIncorporacionCartera(contexto, usuario), enPausa),
                    new TransaccionDeComando(contexto), new BloqueoCarteraUsuario(contexto), CaeManager.IntegrationTests.OutboundTenantTecAbierto.Instancia)
                .Handle(new AsignarCarteraGestorCaeCommand(_gestorA, [_beneficiarioSinPrincipal.Id], null), CancellationToken.None));
        await enPausa.Alcanzada;

        // La designación no ve esa cartera sin confirmar: solo el índice único la detiene.
        var designar = Designar(_administrador, Roles.Administrador, _operador.Id, _operacionSinPrincipal, _gestorB);
        (await Task.WhenAny(designar, Task.Delay(TimeSpan.FromSeconds(3)))).Should().NotBeSameAs(designar);

        enPausa.Soltar();
        (await emitir).EsExitoso.Should().BeTrue();
        (await designar).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.CambioMientrasDecidias);
        (await PrincipalesAsync(_operacionSinPrincipal)).Should().Equal(_gestorA);
    }

    // ── Opción A (decisión de Chris del 2026-11-14, PR #2223), que supera D-9: reactivar la delegación
    // no repone ninguna Asignación de Cartera ni la marca de principal ──

    [Fact]
    public async Task Desactivar_y_reactivar_la_delegacion_no_repone_ninguna_cartera_ni_la_marca_de_principal()
    {
        (await DesactivarDelegacion()).EsExitoso.Should().BeTrue();

        var cerradas = await CarterasAsync(_operacion);
        cerradas.Should().OnlyContain(c => c.Estado == EstadoAsignacion.Cerrada && !c.EsPrincipal,
            "control: la cascada cierra las tres carteras y una cartera cerrada no es principal de nada");
        cerradas.Where(c => c.EraPrincipalAlCerrarsePorCascada).Select(c => c.UsuarioId).Should().Equal([_gestorA],
            "control: la cascada deja escrito quién era el principal, como histórico sin lector");

        var reactivar = await ReactivarDelegacion();
        reactivar.EsExitoso.Should().BeTrue(reactivar.EsFallido ? reactivar.Error.Codigo : null);

        var nueva = await OperacionVigenteAsync();
        nueva.Should().NotBe(_operacion, "control: reactivar abre una operación nueva, no reabre la cerrada");
        (await CarterasAsync(nueva)).Should().BeEmpty(
            "reactivar no repone las carteras de Gestor CAE que cerró la cascada, tampoco la del principal");
        (await PrincipalesAsync(nueva)).Should().BeEmpty("ni la marca de principal");
        (await CarterasAsync(_operacion)).Should().OnlyContain(c => c.Estado == EstadoAsignacion.Cerrada,
            "y las cerradas siguen cerradas");
    }

    [Fact]
    public async Task Dos_reactivaciones_a_la_vez_no_dejan_dos_operaciones_ni_reponen_carteras()
    {
        (await DesactivarDelegacion()).EsExitoso.Should().BeTrue();

        // Sin punto de pausa: reactivar ya no pasa por el catálogo de carteras, donde se enganchaba la
        // pausa de la versión D-9. Las dos se lanzan a la vez; el orden lo decide la base, y el invariante
        // vale para cualquier entrelazado: gana una como mucho, y nunca quedan dos operaciones vigentes.
        static async Task<bool> Gano(Task<Result> reactivacion)
        {
            try { return (await reactivacion).EsExitoso; }
            catch (Exception e) when (e is DbUpdateException or InvalidOperationException) { return false; }
        }

        var ganadas = await Task.WhenAll(Gano(ReactivarDelegacion()), Gano(ReactivarDelegacion()));
        ganadas.Count(g => g).Should().Be(1, "una reactiva; la otra pierde, como fallo o como excepción, sin escribir");

        await using var propietario = ContextoPropietario(_operador.Id);
        var vigentes = await propietario.AsignacionesOperacion.AsNoTracking()
            .Where(o => !o.EsRaiz && o.PropietarioTenantId == _beneficiario.Id && o.OperadorTenantId == _operador.Id
                        && o.Estado == EstadoAsignacion.Vigente)
            .Select(o => o.Id).ToListAsync();
        vigentes.Should().ContainSingle("una sola operación reabierta");
        (await CarterasAsync(vigentes[0])).Should().BeEmpty("ninguna de las dos repone carteras");
    }

    /// <summary>
    /// El entrelazado que hacía intermitente al test de arriba (issue #2232), forzado: una
    /// reactivación ya decidió por el estado de la delegación (revocada) y se detiene justo antes de
    /// abrir la operación; la otra llega entonces. Sin bloqueo, la segunda decidía con la delegación
    /// revocada que leyó, abría la operación y confirmaba; la primera, al seguir, encontraba esa
    /// operación ya confirmada, la tomaba por suya y también daba éxito.
    ///
    /// <para>
    /// Sin tiempos: la primera no se suelta hasta que <c>pg_stat_activity</c> enseña a la segunda
    /// esperando el <c>FOR UPDATE</c> de la delegación. Mientras la primera siga en pausa no ha
    /// confirmado nada, así que la segunda leyó, fuera de la transacción, la delegación revocada: llega
    /// al bloqueo con la misma lectura que antes la dejaba pasar. Sin el bloqueo nunca aparece esa
    /// espera: la segunda termina sola y el test falla, tarde lo que tarde en llegar.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Una_reactivacion_que_llega_mientras_otra_decide_espera_a_que_confirme_y_pierde()
    {
        (await DesactivarDelegacion()).EsExitoso.Should().BeTrue();

        var enPausa = new Pausa("antes:abrir-operacion");
        var primera = ReactivarDelegacion(enPausa);
        await enPausa.Alcanzada;

        var segunda = ReactivarDelegacion();
        try
        {
            await EsperarEnElBloqueoDeLaDelegacionAsync(segunda);
        }
        finally
        {
            enPausa.Soltar();
        }

        var resultados = await Task.WhenAll(primera, segunda);
        resultados.Count(r => r.EsExitoso).Should().Be(1, "una reactiva; la otra pierde, como fallo o como excepción, sin escribir");
        resultados[0].EsExitoso.Should().BeTrue("la primera tenía la delegación bloqueada");
        resultados[1].Error.Codigo.Should().Be("DelegacionTenant.YaActiva",
            "cuando la segunda puede decidir, la delegación ya está activa");

        var nueva = await OperacionVigenteAsync(); // SingleAsync: una sola operación vigente
        (await CarterasAsync(nueva)).Should().BeEmpty("ninguna de las dos repone carteras");
    }

    // ── Arnés ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Como la ejecuta la Dirección CAE del Operador CAE externo desde su propia casa: alcanza a toda la
    /// organización, así que no necesita Asignación de Cartera propia sobre el Tenant propietario
    /// (decisiones del 2026-10-26). _gestorSinCoordinador no serviría: su cartera es sobre otro Tenant
    /// propietario.
    /// </summary>
    private Task<Result> DesactivarDelegacion() =>
        EnArnes(_direccion, Roles.DireccionCae, _operador.Id, (usuario, contexto, directorio, sp) =>
            new DesactivarDelegacionTenantCommandHandler(
                    new DelegacionTenantRepository(contexto), usuario,
                    new AsignacionesOperativasWriter(contexto, sp.GetRequiredService<ITenantActual>(), usuario), contexto, sp.GetRequiredService<ITenantActual>(),
                    directorio, contexto, new CatalogoIncorporacionCartera(contexto, usuario),
                    new TransaccionDeComando(contexto))
                .Handle(new DesactivarDelegacionTenantCommand(_delegacion), CancellationToken.None));

    /// <summary>
    /// Como la ejecuta el Administrador del Tenant propietario desde su casa (decisión SEG-7 del
    /// 2026-10-31), único que reactiva. Lo que ve de las cuentas del Operador CAE externo es lo que se
    /// ve desde ese Tenant: las vinculadas a él.
    /// </summary>
    private Task<Result> ReactivarDelegacion(Pausa? pausa = null) =>
        EnArnes(_administradorDelPropietario, Roles.Administrador, _beneficiario.Id, (usuario, contexto, directorio, sp) =>
            new ReactivarDelegacionTenantCommandHandler(
                    new DelegacionTenantRepository(contexto), usuario,
                    EscritorConPausa.Envolver(
                        new AsignacionesOperativasWriter(contexto, sp.GetRequiredService<ITenantActual>(), usuario), pausa),
                    contexto, contexto,
                    new TransaccionDeComando(contexto), sp.GetRequiredService<ITenantActual>(),
                    new AutorizacionDelegacionPorAdministradorDelCliente(sp.GetRequiredService<UserManager<ApplicationUser>>()))
                .Handle(new ReactivarDelegacionTenantCommand(_delegacion), CancellationToken.None));

    /// <summary>La operación externa vigente del Operador CAE sobre el beneficiario con principal.</summary>
    private async Task<Guid> OperacionVigenteAsync()
    {
        await using var propietario = ContextoPropietario(_operador.Id);
        return await propietario.AsignacionesOperacion.AsNoTracking()
            .Where(o => !o.EsRaiz && o.PropietarioTenantId == _beneficiario.Id && o.OperadorTenantId == _operador.Id
                        && o.Estado == EstadoAsignacion.Vigente)
            .Select(o => o.Id).SingleAsync();
    }

    /// <summary>
    /// Vuelve cuando, vista desde una conexión aparte, una sesión de <c>cae_app_runtime</c> de esta
    /// base (única por instancia del test) está detenida en el <c>FOR UPDATE</c> de la delegación.
    /// Falla si el comando que se espera termina antes, porque entonces no esperó al bloqueo, o si no
    /// llega a esperarlo dentro de un tope holgado.
    /// </summary>
    private async Task EsperarEnElBloqueoDeLaDelegacionAsync(Task comando)
    {
        await using var observador = new NpgsqlConnection(_cadenaConexion);
        await observador.OpenAsync();
        await using var esperando = new NpgsqlCommand(
            """
            SELECT count(*) FROM pg_stat_activity
            WHERE datname = current_database() AND usename = 'cae_app_runtime' AND wait_event_type = 'Lock'
              AND query ILIKE '%FOR UPDATE%' AND query LIKE '%"DelegacionesTenant"%'
            """, observador);
        var limite = DateTime.UtcNow.AddSeconds(60);
        while ((long)(await esperando.ExecuteScalarAsync())! == 0)
        {
            comando.IsCompleted.Should().BeFalse(
                "la segunda reactivación decide por la misma delegación: tiene que quedarse esperando su bloqueo, no terminar sola");
            DateTime.UtcNow.Should().BeBefore(limite, "la segunda reactivación debe llegar a esperar el bloqueo de la delegación");
            await Task.Delay(25);
        }
    }


    private async Task<List<Guid>> PrincipalesAsync(Guid operacionId)
    {
        await using var propietario = ContextoPropietario(_operador.Id);
        return await propietario.AsignacionesCartera.AsNoTracking()
            .Where(c => c.AsignacionOperacionId == operacionId && c.EsPrincipal)
            .Select(c => c.UsuarioId).ToListAsync();
    }

    private async Task<List<AsignacionCartera>> CarterasAsync(Guid operacionId)
    {
        await using var propietario = ContextoPropietario(_operador.Id);
        return await propietario.AsignacionesCartera.AsNoTracking()
            .Where(c => c.AsignacionOperacionId == operacionId).ToListAsync();
    }

    private static async Task<List<string>> RolesDeAsync(CaeManagerDbContext contexto, Guid usuarioId) =>
        await (from ur in contexto.UserRoles
               join r in contexto.Roles on ur.RoleId equals r.Id
               where ur.UserId == usuarioId
               select r.Name!).ToListAsync();

    private Task<Result> Designar(
        Guid usuarioId, string rolDeSesion, Guid origen, Guid operacionId, Guid destino, Pausa? pausa = null) =>
        EnArnes(usuarioId, rolDeSesion, origen, (usuario, contexto, directorio, _) =>
        {
            ICatalogoIncorporacionCartera catalogo = new CatalogoIncorporacionCartera(contexto, usuario);
            return new DesignarGestorCaePrincipalCommandHandler(
                    usuario, directorio, directorio, pausa is null ? catalogo : new CatalogoConPausa(catalogo, pausa),
                    new TransaccionDeComando(contexto), new BloqueoCarteraUsuario(contexto),
                    CaeManager.IntegrationTests.OutboundTenantTecAbierto.Instancia)
                .Handle(new DesignarGestorCaePrincipalCommand(operacionId, destino), CancellationToken.None);
        });

    private Task<Result> Retirar(Guid gestor, Tenant beneficiario) =>
        EnArnes(_administrador, Roles.Administrador, _operador.Id, (usuario, contexto, directorio, _) =>
            new AsignarCarteraGestorCaeCommandHandler(
                    usuario, directorio, directorio, new CatalogoIncorporacionCartera(contexto, usuario),
                    new TransaccionDeComando(contexto), new BloqueoCarteraUsuario(contexto), CaeManager.IntegrationTests.OutboundTenantTecAbierto.Instancia)
                .Handle(new AsignarCarteraGestorCaeCommand(gestor, null, [beneficiario.Id]), CancellationToken.None));

    private Task<Result> Asumir(Guid usuarioId, string rolDeSesion, Guid origen, Guid operacionId, Pausa? pausa = null) =>
        EnArnes(usuarioId, rolDeSesion, origen, (usuario, contexto, directorio, _) =>
        {
            ICatalogoIncorporacionCartera catalogo = new CatalogoIncorporacionCartera(contexto, usuario);
            return new AsumirPrincipalDeOperacionCommandHandler(
                    usuario, directorio, pausa is null ? catalogo : new CatalogoConPausa(catalogo, pausa),
                    new TransaccionDeComando(contexto), new BloqueoCarteraUsuario(contexto),
                    CaeManager.IntegrationTests.OutboundTenantTecAbierto.Instancia)
                .Handle(new AsumirPrincipalDeOperacionCommand(operacionId), CancellationToken.None);
        });

    private Task<AlertaDePrincipal> Alerta(Guid usuarioId, string rolDeSesion, Guid origen) =>
        EnArnes(usuarioId, rolDeSesion, origen, (usuario, contexto, directorio, _) =>
            new ObtenerOperacionesSinPrincipalQueryHandler(
                    usuario, directorio, new CatalogoIncorporacionCartera(contexto, usuario),
                    CaeManager.IntegrationTests.OutboundTenantTecAbierto.Instancia)
                .Handle(new ObtenerOperacionesSinPrincipalQuery(), CancellationToken.None));

    private Task<IReadOnlyList<CarterasDeOperacion>> Personas(Guid usuarioId, string rolDeSesion, Guid origen, Guid? tenantId) =>
        EnArnes(usuarioId, rolDeSesion, origen, (usuario, contexto, directorio, _) =>
            new ObtenerPersonasConCarteraQueryHandler(
                    usuario, directorio, new CatalogoIncorporacionCartera(contexto, usuario),
                    CaeManager.IntegrationTests.OutboundTenantTecAbierto.Instancia, directorio, contexto, contexto)
                // Sin Tenant se pide la unión de forma explícita: sin la marca, la Query sale vacía antes de
                // leer el catálogo bajo RLS y el BeEmpty del Operador CAE externo ajeno dejaría de medir nada.
                .Handle(new ObtenerPersonasConCarteraQuery(tenantId, TodosLosTenantsOperados: tenantId is null), CancellationToken.None));

    private Task<IReadOnlyList<CarterasDeOperacion>> OperadoresDeMiTenant(Guid usuarioId, string rolDeSesion, Guid origen) =>
        EnArnes(usuarioId, rolDeSesion, origen, (usuario, contexto, directorio, servicios) =>
            new ObtenerOperadoresCaeDeMiTenantQueryHandler(
                    usuario, servicios.GetRequiredService<ITenantActual>(), directorio, new CatalogoIncorporacionCartera(contexto, usuario))
                .Handle(new ObtenerOperadoresCaeDeMiTenantQuery(), CancellationToken.None));

    private async Task PonerAvatarAsync(Guid usuarioId, string clave)
    {
        await using var contexto = ContextoPropietario(_operador.Id);
        var cuenta = await contexto.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == usuarioId);
        cuenta.Avatar = clave;
        await contexto.SaveChangesAsync();
    }

    /// <summary>Si la sesión de ese usuario puede abrir el Tenant, y con qué rol efectivo por la vía de Operación.</summary>
    private Task<(bool Abre, string? Rol)> Abre(Guid usuarioId, string rolDeSesion, Guid origen, Guid tenantId) =>
        EnArnes(usuarioId, rolDeSesion, origen, async (_, contexto, _, _) =>
        {
            var ahora = DateTime.UtcNow;
            var operacion = await TenantsBeneficiariosAutorizados.OperacionQueAutorizaAsync(
                contexto, contexto, usuarioId, origen, tenantId, rolDeSesion, ahora, CancellationToken.None);
            if (operacion is null)
                return (await TenantsBeneficiariosAutorizados.EstaAutorizadoAsync(
                    contexto, contexto, usuarioId, origen, tenantId, rolDeSesion, ahora, CancellationToken.None), (string?)null);

            // Decisión Chris 2026-10-20: el rol efectivo es el perfil de origen, no el de la cartera.
            return (true, await TenantsBeneficiariosAutorizados.RolEnTenantDelegadoAsync(
                contexto, contexto, usuarioId, origen, tenantId, operacion.Value, rolDeSesion, rolDeSesion, ahora, CancellationToken.None));
        });

    private async Task<T> EnArnes<T>(
        Guid usuarioId, string rolDeSesion, Guid origen,
        Func<AsignarCarteraGestorCaeBajoRuntimeTests.UsuarioDeSesion, CaeManagerDbContext, DirectorioUsuariosTenant, IServiceProvider, Task<T>> ejecutar)
    {
        var usuario = new AsignarCarteraGestorCaeBajoRuntimeTests.UsuarioDeSesion(usuarioId, rolDeSesion, origen);
        var tenantActual = new TenantSegunAmbito(origen);
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion), npgsql =>
            {
                npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                // Como producción: la transacción explícita del Command convive con la estrategia de reintento.
                npgsql.EnableRetryOnFailure(maxRetryCount: 2, maxRetryDelay: TimeSpan.FromSeconds(1), errorCodesToAdd: null);
            })
            .AddInterceptors(
                new AuditoriaInterceptor(new ActorFijo(ActorAuditoria.Normal(usuarioId))),
                new TenantSelladoInterceptor(tenantActual),
                new TenantRlsConnectionInterceptor(tenantActual, new SinTenantSeleccionado(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor())
            .Options;

        await using var contexto = new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);

        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        servicios.AddSingleton<ITenantActual>(tenantActual);
        servicios.AddScoped<PuertaAccesoDatos>();
        servicios.AddSingleton(contexto);
        servicios.AddScoped<ITenantsQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        servicios.AddScoped<DirectorioUsuariosTenant>();
        // El directorio exige la sesión (Ámbito efectivo); el arnés que no la registra recibe la de por defecto.
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<CaeManager.Application.Common.ICurrentUserService>(servicios, new CurrentUserServiceFalso());
        servicios.AddIdentityCore<ApplicationUser>()
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<CaeManagerDbContext>()
            .AddDefaultTokenProviders();
        await using var proveedor = servicios.BuildServiceProvider();
        using var ambito = proveedor.CreateScope();
        var directorio = ambito.ServiceProvider.GetRequiredService<DirectorioUsuariosTenant>();

        // Cada llamada en su propio flujo asíncrono: el ámbito de Tenant explícito de un comando
        // en pausa no se filtra al que corre a la vez por la otra conexión.
        return await Task.Run(() => ejecutar(usuario, contexto, directorio, ambito.ServiceProvider));
    }

    /// <summary>Punto en el que un comando se detiene hasta que el test lo suelta.</summary>
    private sealed class Pausa(string paso)
    {
        private readonly TaskCompletionSource _alcanzada = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _soltada = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Alcanzada => _alcanzada.Task.WaitAsync(TimeSpan.FromSeconds(60));
        public void Soltar() => _soltada.TrySetResult();

        public Task EnAsync(string pasoActual)
        {
            if (pasoActual != paso || _alcanzada.Task.IsCompleted)
                return Task.CompletedTask;
            _alcanzada.TrySetResult();
            return _soltada.Task.WaitAsync(TimeSpan.FromSeconds(120));
        }
    }

    /// <summary>
    /// El escritor de producción con un punto de pausa justo antes de abrir la operación delegada: la
    /// reactivación ya ha decidido por el estado de la delegación y todavía no ha escrito nada.
    /// </summary>
    private sealed class EscritorConPausa(IAsignacionesOperativasWriter real, Pausa pausa) : IAsignacionesOperativasWriter
    {
        public static IAsignacionesOperativasWriter Envolver(IAsignacionesOperativasWriter real, Pausa? pausa) =>
            pausa is null ? real : new EscritorConPausa(real, pausa);

        public Task AsegurarCarteraTenantEnteroAsync(Guid p, Guid g, CancellationToken c = default) => real.AsegurarCarteraTenantEnteroAsync(p, g, c);
        public Task AsegurarOperacionRaizAsync(Guid p, DateTime d, CancellationToken c = default) => real.AsegurarOperacionRaizAsync(p, d, c);

        public async Task<AsignacionOperacion> AbrirOperacionDelegadaAsync(
            Guid p, Guid o, DateTime d, DateTime? h, CancellationToken c = default)
        {
            await pausa.EnAsync("antes:abrir-operacion");
            return await real.AbrirOperacionDelegadaAsync(p, o, d, h, c);
        }

        public Task CerrarOperacionDelegadaAsync(Guid p, Guid o, MotivoCierreAsignacion m, CancellationToken c = default) => real.CerrarOperacionDelegadaAsync(p, o, m, c);
        public Task AbrirCarteraOperadorAsync(AsignacionOperacion op, Guid u, string r, CancellationToken c = default) => real.AbrirCarteraOperadorAsync(op, u, r, c);
        public Task AbrirCarteraOperadorAsync(Guid p, Guid o, Guid u, string r, CancellationToken c = default) => real.AbrirCarteraOperadorAsync(p, o, u, r, c);
        public Task CerrarCarteraOperadorAsync(Guid p, Guid o, Guid u, MotivoCierreAsignacion m, CancellationToken c = default) => real.CerrarCarteraOperadorAsync(p, o, u, m, c);
    }

    private sealed class CatalogoConPausa(ICatalogoIncorporacionCartera real, Pausa pausa) : ICatalogoIncorporacionCartera
    {
        public Task<IReadOnlyList<TenantCandidatoIncorporacion>> ObtenerCandidatosAsync(Guid o, Guid u, CancellationToken c = default) => real.ObtenerCandidatosAsync(o, u, c);
        public Task<IReadOnlyList<TenantCandidatoIncorporacion>> ObtenerAsignablesAsync(Guid o, CancellationToken c = default) => real.ObtenerAsignablesAsync(o, c);
        public Task<AsignacionOperacion?> ObtenerOperacionVigenteAsync(Guid id, CancellationToken c = default) => real.ObtenerOperacionVigenteAsync(id, c);
        public Task<ResultadoIncorporacionCartera> IncorporarAsync(SolicitudIncorporacionCartera s, CancellationToken c = default) => real.IncorporarAsync(s, c);
        public Task<ResultadoApoyoCartera> IncorporarApoyoAsync(PropuestaApoyoCartera p, CancellationToken c = default) => real.IncorporarApoyoAsync(p, c);
        public Task<ResultadoIncorporacionCartera> IncorporarAsync(Guid p, Guid o, Guid op, Guid u, CancellationToken c = default) => real.IncorporarAsync(p, o, op, u, c);
        public Task<IReadOnlyList<TenantEnCarteraDeGestor>> ObtenerCarteraUniversalAsync(Guid o, Guid u, CancellationToken c = default) => real.ObtenerCarteraUniversalAsync(o, u, c);
        public Task<bool> RetirarCarteraUniversalAsync(Guid p, Guid o, Guid u, Guid a, CancellationToken c = default) => real.RetirarCarteraUniversalAsync(p, o, u, a, c);
        public Task<IReadOnlyList<ApoyoVivoDeCartera>> ObtenerApoyosVivosAsync(Guid o, CancellationToken c = default) => real.ObtenerApoyosVivosAsync(o, c);
        public Task<ResultadoRetiradaApoyo> RetirarCarteraDeApoyoAsync(PropuestaApoyoCartera p, Guid a, bool e, CancellationToken c = default) => real.RetirarCarteraDeApoyoAsync(p, a, e, c);
        public Task<IReadOnlyList<CarteraVivaDeOperacion>> ObtenerCarterasVivasAsync(Guid o, Guid? p, CancellationToken c = default) => real.ObtenerCarterasVivasAsync(o, p, c);
        public Task<IReadOnlyList<OperacionConPrincipal>> ObtenerOperacionesDondeEsPrincipalAsync(Guid o, Guid u, CancellationToken c = default) => real.ObtenerOperacionesDondeEsPrincipalAsync(o, u, c);

        public async Task<bool> ApagarPrincipalAsync(Guid o, Guid op, Guid u, CancellationToken c = default)
        {
            await pausa.EnAsync("antes:apagar");
            return await real.ApagarPrincipalAsync(o, op, u, c);
        }

        public async Task<bool> EncenderPrincipalAsync(Guid o, Guid op, Guid u, CancellationToken c = default)
        {
            await pausa.EnAsync("antes:encender");
            return await real.EncenderPrincipalAsync(o, op, u, c);
        }

        public Task<ResultadoRelevoPrincipal> RelevarPrincipalAsync(Guid p, Guid o, Guid op, Guid u, CancellationToken c = default) => real.RelevarPrincipalAsync(p, o, op, u, c);
        public Task RetirarAsync(SolicitudIncorporacionCartera s, CancellationToken c = default) => real.RetirarAsync(s, c);

        public async Task<bool> GuardarDetectandoCarreraAsync(CancellationToken c = default)
        {
            var guardado = await real.GuardarDetectandoCarreraAsync(c);
            await pausa.EnAsync("despues:guardar");
            return guardado;
        }

        public void DescartarPendientes() => real.DescartarPendientes();
        public Task<IReadOnlySet<Guid>> FiltrarCarterasVigentesAsync(IReadOnlyCollection<Guid> ids, CancellationToken c = default) => real.FiltrarCarterasVigentesAsync(ids, c);
    }

    private CaeManagerDbContext ContextoPropietario(Guid tenantId)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenantId };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }

    /// <summary>Como el <c>TenantActual</c> de la web: el ámbito explícito manda sobre el de la sesión.</summary>
    private sealed class TenantSegunAmbito(Guid tenantDeSesion) : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual ?? tenantDeSesion;
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }
}
