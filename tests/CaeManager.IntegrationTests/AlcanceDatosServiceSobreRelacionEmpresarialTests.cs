using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Subcontratas;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace CaeManager.IntegrationTests;

/// <summary>
/// Paridad de <see cref="AlcanceDatosService.ObtenerEmpresaIdsVisiblesAsync"/>
/// y <see cref="AlcanceDatosService.ObtenerSubcontrataIdsVisiblesAsync"/> —
/// primer test obligatorio de F4 (ver
/// Project-Hydra-Negocio/tecnico/f4-diseno-fisico-relacionempresarial-2026-08-26.md § 6/8ter en el
/// repositorio de negocio).
///
/// <para>
/// <b>Su nombre cambió en el cierre de F4, y el motivo importa</b>: mientras
/// existieron las tres tablas puente, cada fixture se sembraba por duplicado
/// (legacy + arista) y la suite servía de prueba de PARIDAD — se ejecutó
/// contra la implementación anterior a F4 (que leía legacy) y contra la
/// posterior (que lee solo la arista), con las mismas aserciones y el mismo
/// resultado. Esa paridad ya está demostrada y no puede volver a medirse:
/// las tablas legacy se retiraron. Lo que esta suite sigue probando —y por
/// eso no se borra— es que el alcance de datos se resuelve correctamente
/// sobre <c>RelacionEmpresarial</c>, incluida la frontera entre tenants.
/// Llamarla "Paridad" después del DROP sería un nombre que miente sobre lo
/// que el instrumento puede observar.
/// </para>
/// </summary>
public class AlcanceDatosServiceSobreRelacionEmpresarialTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto(_tenant);
        await contexto.Database.MigrateAsync();
    }

    public async Task DisposeAsync() => await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    /// <summary>
    /// Escenario 1 (Empresa propia → Cliente) + escenario 3 (múltiples
    /// relaciones): un Cliente visible con DOS Empresas propias vinculadas.
    /// </summary>
    [Fact]
    public async Task Empresa_propia_a_Cliente_con_multiples_relaciones()
    {
        Guid cliente, empresaUno, empresaDos;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cli = Empresa.CrearComoCliente("Cliente Paridad Uno S.A.", "B12345674", false, null, null);
            var e1 = new Empresa("Empresa Paridad Uno S.L.", "B10380186");
            var e2 = new Empresa("Empresa Paridad Dos S.L.", "B10380194");
            contexto.Empresas.AddRange(cli, e1, e2);
            await contexto.SaveChangesAsync();
            cliente = cli.Id; empresaUno = e1.Id; empresaDos = e2.Id;

            var ahora = DateTime.UtcNow;
            contexto.RelacionesEmpresariales.AddRange(
                RelacionEmpresarial.Migrar(empresaUno, cliente, ahora, ahora),
                RelacionEmpresarial.Migrar(empresaDos, cliente, ahora, ahora));
            await contexto.SaveChangesAsync();
        }

        var visibles = await ResolverEmpresaIdsParaGestorConCarteraAsync(cliente);
        visibles.Should().NotBeNull().And.BeEquivalentTo([empresaUno, empresaDos]);
    }

    /// <summary>Escenario 2: Subcontrata → Cliente, vía la relación directa.</summary>
    [Fact]
    public async Task Subcontrata_a_Cliente_directa()
    {
        Guid cliente, subcontrata;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cli = Empresa.CrearComoCliente("Cliente Paridad Dos S.A.", "B10380202", false, null, null);
            var sub = Empresa.CrearComoSubcontrata("Subcontrata Paridad S.L.", "B10380210", NivelServicioSubcontrata.Gestionada.ToString());
            contexto.Empresas.AddRange(cli, sub);
            await contexto.SaveChangesAsync();
            cliente = cli.Id; subcontrata = sub.Id;

            var ahora = DateTime.UtcNow;
            contexto.RelacionesEmpresariales.Add(RelacionEmpresarial.Migrar(subcontrata, cliente, ahora, ahora));
            await contexto.SaveChangesAsync();
        }

        var visibles = await ResolverSubcontrataIdsParaGestorConCarteraAsync(cliente, empresaIdsVisibles: []);
        visibles.Should().NotBeNull().And.BeEquivalentTo([subcontrata]);
    }

    /// <summary>
    /// Escenario 5: una Empresa propia SIN NivelServicio (no es subcontrata)
    /// no debe colarse en ObtenerSubcontrataIdsVisiblesAsync aunque tenga una
    /// relación con el mismo Cliente.
    /// </summary>
    [Fact]
    public async Task Empresa_sin_NivelServicio_no_aparece_como_subcontrata_visible()
    {
        Guid cliente, empresaPropia;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cli = Empresa.CrearComoCliente("Cliente Paridad Tres S.A.", "B10380228", false, null, null);
            var empresa = new Empresa("Empresa Sin Nivel S.L.", "B10380236"); // NivelServicio null — no es subcontrata
            contexto.Empresas.AddRange(cli, empresa);
            await contexto.SaveChangesAsync();
            cliente = cli.Id; empresaPropia = empresa.Id;

            var ahora = DateTime.UtcNow;
            contexto.RelacionesEmpresariales.Add(RelacionEmpresarial.Migrar(empresaPropia, cliente, ahora, ahora));
            await contexto.SaveChangesAsync();
        }

        var usuarioId = await OtorgarCarteraAsync(cliente);
        var empresaIdsVisibles = await ResolverEmpresaIdsParaUsuarioAsync(usuarioId);
        var subcontrataIdsVisibles = await ResolverSubcontrataIdsParaUsuarioAsync(usuarioId);

        empresaIdsVisibles.Should().Contain(empresaPropia);
        subcontrataIdsVisibles.Should().NotContain(empresaPropia,
            "no tiene NivelServicio: es una Empresa propia con relación directa, no una subcontrata");
    }

    /// <summary>
    /// Listados 5/7: «Deshacer» de la baja de una Subcontrata. La lista de gestión se deriva de las
    /// Empresas vivas, así que nunca contiene la eliminada; <c>SubcontrataEliminadaParaGestionVisibleAsync</c>
    /// decide con las mismas coordenadas (rol, cartera y Relación Empresarial vigente) sin pasar por
    /// la Empresa. Quien podía darla de baja puede restaurarla, y nadie más.
    /// </summary>
    [Fact]
    public async Task Una_subcontrata_eliminada_sigue_al_alcance_de_gestion_de_quien_lleva_a_su_cliente_y_de_nadie_mas()
    {
        Guid cliente, subcontrata;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cli = Empresa.CrearComoCliente("Cliente Deshacer S.A.", "B10380202", false, null, null);
            var sub = Empresa.CrearComoSubcontrata("Subcontrata Deshacer S.L.", "B10380210", NivelServicioSubcontrata.Gestionada.ToString());
            contexto.Empresas.AddRange(cli, sub);
            await contexto.SaveChangesAsync();
            cliente = cli.Id; subcontrata = sub.Id;

            var ahora = DateTime.UtcNow;
            contexto.RelacionesEmpresariales.Add(RelacionEmpresarial.Migrar(subcontrata, cliente, ahora, ahora));
            await contexto.SaveChangesAsync();

            sub.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
        }

        var gestorConCartera = await OtorgarCarteraAsync(cliente);

        async Task<bool> VisibleParaAsync(Guid usuarioId, string rol)
        {
            await using var contexto = CrearContexto(_tenant);
            var servicio = new AlcanceDatosService(
                contexto, new CurrentUserServiceFalso(usuarioId, rol, tenantOrigenId: _tenant),
                new TenantActualAmbiental { TenantId = _tenant }, new SesionPrivilegiadaAusente());
            return await servicio.SubcontrataEliminadaParaGestionVisibleAsync(subcontrata);
        }

        (await ResolverSubcontrataIdsParaUsuarioAsync(gestorConCartera)).Should().NotContain(subcontrata,
            "control: la lista de vivas no la trae, por eso la restauración no puede decidir con ella");

        (await VisibleParaAsync(gestorConCartera, "GestorCae")).Should().BeTrue("lleva al Cliente con el que la Subcontrata tiene Relación vigente");
        (await VisibleParaAsync(Guid.NewGuid(), "GestorCae")).Should().BeFalse("un Gestor CAE sin cartera no la alcanza");
        (await VisibleParaAsync(gestorConCartera, "Cliente")).Should().BeFalse("el rol Cliente (portal) lee, no gestiona (REC-159)");
        (await VisibleParaAsync(Guid.NewGuid(), "Administrador")).Should().BeTrue("el Administrador del Tenant tiene alcance total");
    }

    /// <summary>Escenario 4: los datos de otro tenant no se filtran al alcance de este.</summary>
    [Fact]
    public async Task Datos_de_otro_tenant_no_se_filtran_al_alcance()
    {
        var otroTenant = Guid.NewGuid();
        Guid cliente, empresaDeMiTenant;

        await using (var contexto = CrearContexto(_tenant))
        {
            var cli = Empresa.CrearComoCliente("Cliente Paridad Cuatro S.A.", "B10380244", false, null, null);
            var empresa = new Empresa("Empresa Mi Tenant S.L.", "B10380251");
            contexto.Empresas.AddRange(cli, empresa);
            await contexto.SaveChangesAsync();
            cliente = cli.Id; empresaDeMiTenant = empresa.Id;

            var ahora = DateTime.UtcNow;
            contexto.RelacionesEmpresariales.Add(RelacionEmpresarial.Migrar(empresaDeMiTenant, cliente, ahora, ahora));
            await contexto.SaveChangesAsync();
        }

        await using (var contextoOtroTenant = CrearContexto(otroTenant))
        {
            var cliOtro = Empresa.CrearComoCliente("Cliente De Otro Tenant S.A.", "B10380269", false, null, null);
            var empresaOtro = new Empresa("Empresa De Otro Tenant S.L.", "B10380277");
            contextoOtroTenant.Empresas.AddRange(cliOtro, empresaOtro);
            await contextoOtroTenant.SaveChangesAsync();
            var ahora = DateTime.UtcNow;
            contextoOtroTenant.RelacionesEmpresariales.Add(RelacionEmpresarial.Migrar(empresaOtro.Id, cliOtro.Id, ahora, ahora));
            await contextoOtroTenant.SaveChangesAsync();
        }

        var visibles = await ResolverEmpresaIdsParaGestorConCarteraAsync(cliente);
        visibles.Should().NotBeNull().And.BeEquivalentTo([empresaDeMiTenant],
            "el filtro global de tenant debe excluir la Empresa del otro tenant aunque comparta el mismo proceso de prueba");
    }

    /// <summary>Escenario 6, control negativo: sin cartera asignada, vacío — nunca null, nunca "todo".</summary>
    [Fact]
    public async Task Sin_cartera_asignada_EmpresaIds_y_SubcontrataIds_son_vacios_no_null()
    {
        await using var contexto = CrearContexto(_tenant);
        var usuarioSinCartera = Guid.NewGuid();
        var servicio = new AlcanceDatosService(
            contexto,
            new CurrentUserServiceFalso(usuarioSinCartera, "GestorCae", tenantOrigenId: _tenant),
            new TenantActualAmbiental { TenantId = _tenant },
            new SesionPrivilegiadaAusente());

        (await servicio.ObtenerEmpresaIdsVisiblesAsync()).Should().NotBeNull().And.BeEmpty();
        (await servicio.ObtenerSubcontrataIdsVisiblesAsync()).Should().NotBeNull().And.BeEmpty();
    }

    /// <summary>
    /// El rol Cliente (usuario de portal) SÍ ve Empresas para leer su
    /// documentación —es lo que un portal CAE existe para enseñar— pero NO
    /// para operar sobre ellas. Sin esta separación, un contacto de una
    /// empresa cliente externa alcanzaba el historial de reclamaciones a las
    /// contratistas y los adjuntos de sus hilos de correo, porque la cartera
    /// de Empresas se DERIVA de la de Clientes (hallazgo de la revisión
    /// adversaria de REC-003).
    ///
    /// Va contra el servicio REAL a propósito: la regla vive en Infrastructure
    /// (necesita el rol), así que un test con AlcanceDatosServiceFalso no
    /// puede observarla — comprobado por mutación, el doble la deja pasar.
    /// </summary>
    [Fact]
    public async Task El_rol_Cliente_ve_Empresas_para_leer_pero_ninguna_para_gestionar()
    {
        Guid clienteId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cliente = Empresa.CrearComoCliente("Cliente Portal S.L.", "B10380186", false, null, null);
            var proveedora = new Empresa("Contratista del Portal S.L.", "B87654323");
            contexto.Empresas.AddRange(cliente, proveedora);
            await contexto.SaveChangesAsync();

            contexto.Centros.Add(new Centro(cliente.Id, proveedora.Id, "Centro del portal"));
            await contexto.SaveChangesAsync();
            clienteId = cliente.Id;
        }

        var usuarioPortal = Guid.NewGuid();
        await using (var contexto = CrearContexto(_tenant))
        {
            var usuario = await contexto.Users.FindAsync(usuarioPortal);
            if (usuario is null)
            {
                contexto.Users.Add(new ApplicationUser
                {
                    Id = usuarioPortal,
                    UserName = $"portal-{usuarioPortal:N}@ejemplo.test",
                    Email = $"portal-{usuarioPortal:N}@ejemplo.test",
                    ClienteId = clienteId,
                    TenantId = _tenant
                });
                await contexto.SaveChangesAsync();
            }
        }

        await using var lectura = CrearContexto(_tenant);
        var servicio = new AlcanceDatosService(
            lectura, new CurrentUserServiceFalso(usuarioPortal, "Cliente", tenantOrigenId: _tenant),
            new TenantActualAmbiental { TenantId = _tenant }, new SesionPrivilegiadaAusente());

        (await servicio.ObtenerEmpresaIdsVisiblesAsync()).Should().NotBeNull().And.NotBeEmpty(
            "el portal enseña la documentación de las contratistas de su propio Cliente");

        (await servicio.ObtenerEmpresaIdsParaGestionAsync()).Should().NotBeNull().And.BeEmpty(
            "pero operar sobre ellas —reclamar, leer el hilo de correo— es del lado de la gestión CAE, no del portal");
    }

    /// <summary>
    /// Gemelo del caso de Empresa para Centro: el rol Cliente (usuario de
    /// portal) ve los Centros de su propio Cliente para leer su estado, pero no
    /// opera sobre ellos. Sin esta separación, ese usuario recibía en claro el
    /// usuario y la contraseña del portal de la Plataforma CAE de un canal.
    ///
    /// Va contra el servicio REAL: la regla vive en Infrastructure (necesita el
    /// rol), así que un test con el doble no puede observarla.
    /// </summary>
    [Fact]
    public async Task El_rol_Cliente_ve_Centros_para_leer_pero_ninguno_para_gestionar()
    {
        Guid clienteId, centroId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cliente = Empresa.CrearComoCliente("Cliente Portal Centros S.L.", "B10380392", false, null, null);
            var proveedora = new Empresa("Contratista del Portal Centros S.L.", "B87654331");
            contexto.Empresas.AddRange(cliente, proveedora);
            await contexto.SaveChangesAsync();

            var centro = new Centro(cliente.Id, proveedora.Id, "Centro del portal");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            clienteId = cliente.Id;
            centroId = centro.Id;
        }

        var usuarioPortal = Guid.NewGuid();
        await using (var contexto = CrearContexto(_tenant))
        {
            contexto.Users.Add(new ApplicationUser
            {
                Id = usuarioPortal,
                UserName = $"portal-{usuarioPortal:N}@ejemplo.test",
                Email = $"portal-{usuarioPortal:N}@ejemplo.test",
                ClienteId = clienteId,
                TenantId = _tenant
            });
            await contexto.SaveChangesAsync();
        }

        await using var lectura = CrearContexto(_tenant);
        var servicio = new AlcanceDatosService(
            lectura, new CurrentUserServiceFalso(usuarioPortal, "Cliente", tenantOrigenId: _tenant),
            new TenantActualAmbiental { TenantId = _tenant }, new SesionPrivilegiadaAusente());

        (await servicio.ObtenerCentroIdsVisiblesAsync()).Should().NotBeNull().And.Contain(centroId,
            "el portal enseña el estado de los Centros de su propio Cliente");

        (await servicio.ObtenerCentroIdsParaGestionAsync()).Should().NotBeNull().And.BeEmpty(
            "pero las credenciales de la Plataforma CAE de un canal son un artefacto interno de la gestión, no del portal");
    }

    /// <summary>
    /// REC-159, gemelo exacto del caso anterior pero en Subcontrata. El rol
    /// Cliente (usuario de portal) SÍ ve Subcontratas para leer su
    /// documentación —misma razón que con Empresa: la cartera se DERIVA de la
    /// de Clientes— pero NO para operar sobre ellas: sin esta separación, ese
    /// mismo usuario recibía la contraseña en claro de la credencial de
    /// acceso al portal de la subcontrata.
    ///
    /// Va contra el servicio REAL a propósito, mismo motivo que el test de
    /// Empresa: la regla vive en Infrastructure (necesita el rol), así que un
    /// test con AlcanceDatosServiceFalso no puede observarla.
    /// </summary>
    [Fact]
    public async Task El_rol_Cliente_ve_Subcontratas_para_leer_pero_ninguna_para_gestionar()
    {
        Guid clienteId;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cliente = Empresa.CrearComoCliente("Cliente Portal Subcontrata S.L.", "B10380285", false, null, null);
            var subcontrata = Empresa.CrearComoSubcontrata("Subcontrata del Portal S.L.", "B10380293", NivelServicioSubcontrata.Gestionada.ToString());
            contexto.Empresas.AddRange(cliente, subcontrata);
            await contexto.SaveChangesAsync();

            var ahora = DateTime.UtcNow;
            contexto.RelacionesEmpresariales.Add(RelacionEmpresarial.Migrar(subcontrata.Id, cliente.Id, ahora, ahora));
            await contexto.SaveChangesAsync();
            clienteId = cliente.Id;
        }

        var usuarioPortal = Guid.NewGuid();
        await using (var contexto = CrearContexto(_tenant))
        {
            contexto.Users.Add(new ApplicationUser
            {
                Id = usuarioPortal,
                UserName = $"portal-sub-{usuarioPortal:N}@ejemplo.test",
                Email = $"portal-sub-{usuarioPortal:N}@ejemplo.test",
                ClienteId = clienteId,
                TenantId = _tenant
            });
            await contexto.SaveChangesAsync();
        }

        await using var lectura = CrearContexto(_tenant);
        var servicio = new AlcanceDatosService(
            lectura, new CurrentUserServiceFalso(usuarioPortal, "Cliente", tenantOrigenId: _tenant),
            new TenantActualAmbiental { TenantId = _tenant }, new SesionPrivilegiadaAusente());

        (await servicio.ObtenerSubcontrataIdsVisiblesAsync()).Should().NotBeNull().And.NotBeEmpty(
            "el portal enseña la documentación de las subcontratas de su propio Cliente");

        (await servicio.ObtenerSubcontrataIdsParaGestionAsync()).Should().NotBeNull().And.BeEmpty(
            "pero operar sobre ellas —leer la credencial de acceso a su portal— es del lado de la gestión CAE, no del portal (REC-159)");
    }

    /// <summary>
    /// REC-159, criterio de aceptación 2, segunda dirección — la que
    /// <c>El_rol_Cliente_ve_Subcontratas_para_leer_pero_ninguna_para_gestionar</c>
    /// no prueba: que para un rol de GESTIÓN (no portal) la cartera de
    /// gestión no se quede corta respecto a la de lectura. Sin este test, una
    /// implementación que devolviera vacío para TODOS los roles pasaría el
    /// primero igual de verde.
    /// </summary>
    [Fact]
    public async Task Rol_de_gestion_ve_las_mismas_Subcontratas_para_gestionar_que_para_leer()
    {
        Guid cliente, subcontrata;
        await using (var contexto = CrearContexto(_tenant))
        {
            var cli = Empresa.CrearComoCliente("Cliente Gestion Subcontrata S.A.", "B10380301", false, null, null);
            var sub = Empresa.CrearComoSubcontrata("Subcontrata Gestion S.L.", "B10380319", NivelServicioSubcontrata.Gestionada.ToString());
            contexto.Empresas.AddRange(cli, sub);
            await contexto.SaveChangesAsync();
            cliente = cli.Id; subcontrata = sub.Id;

            var ahora = DateTime.UtcNow;
            contexto.RelacionesEmpresariales.Add(RelacionEmpresarial.Migrar(subcontrata, cliente, ahora, ahora));
            await contexto.SaveChangesAsync();
        }

        var usuarioId = await OtorgarCarteraAsync(cliente);

        await using var contexto2 = CrearContexto(_tenant);
        var servicio = new AlcanceDatosService(
            contexto2, new CurrentUserServiceFalso(usuarioId, "GestorCae", tenantOrigenId: _tenant),
            new TenantActualAmbiental { TenantId = _tenant }, new SesionPrivilegiadaAusente());

        var visibles = await servicio.ObtenerSubcontrataIdsVisiblesAsync();
        var paraGestion = await servicio.ObtenerSubcontrataIdsParaGestionAsync();

        paraGestion.Should().NotBeNull().And.BeEquivalentTo(visibles,
            "para un rol de gestión la cartera de gestión debe ser exactamente la de lectura, no una restricción adicional");
        paraGestion.Should().Contain(subcontrata);
    }

    /// <summary>
    /// Lo que cuesta a cada persona con la bandeja abierta un mensaje que llega solo: el alcance se vuelve a resolver una vez.
    /// Con una Asignación de Cartera del Tenant entero son cuatro lecturas (cartera, Clientes empresariales, Empresas y
    /// Centros), y la segunda petición del mismo aviso ya no añade ninguna.
    /// </summary>
    [Fact]
    public async Task Volver_a_comprobar_el_acceso_al_llegar_un_mensaje_cuesta_cuatro_lecturas_y_retira_la_cartera_cerrada()
    {
        var usuarioId = Guid.NewGuid();
        var ahora = DateTime.UtcNow;
        await using (var contexto = CrearContexto(_tenant))
        {
            contexto.Empresas.Add(Empresa.CrearComoCliente("Cliente Coste S.A.", "B10380327", false, null, null));
            var raiz = AsignacionOperacion.Raiz(_tenant, ServicioCae.Outbound, ahora.AddDays(-1), ahora);
            contexto.AsignacionesOperacion.Add(raiz);
            contexto.AsignacionesCartera.Add(AsignacionCartera.Interna(raiz, usuarioId, AmbitoAsignacion.Universal, ahora.AddDays(-1), null, ahora));
            await contexto.SaveChangesAsync();
        }

        var contador = new ContadorDeLecturas();
        await using var lectura = CrearContexto(_tenant, contador);
        var servicio = new AlcanceDatosService(
            lectura, new CurrentUserServiceFalso(usuarioId, "GestorCae", tenantOrigenId: _tenant),
            new TenantActualAmbiental { TenantId = _tenant }, new SesionPrivilegiadaAusente());
        var acceso = new AccesoDeRelecturaAutomatica(
            new PuertaAccesoDatos(), servicio, new SesionPrivilegiadaAusente(), new CoordenadaSesionPrivilegiadaAusente(), []);

        // Lo que pide la bandeja: la visibilidad de las conversaciones y los Centros visibles.
        async Task<(int Lecturas, VisibilidadConversacion Visibilidad)> PedirAsync()
        {
            var antes = contador.Lecturas;
            var visibilidad = await VisibilidadConversacion.ResolverAsync(servicio);
            await servicio.ObtenerCentroIdsVisiblesAsync();
            return (contador.Lecturas - antes, visibilidad);
        }

        await PedirAsync();
        (await PedirAsync()).Lecturas.Should().Be(0, "el alcance está memoizado");

        await acceso.RevalidarAsync();
        var trasElAviso = await PedirAsync();
        trasElAviso.Lecturas.Should().Be(4);
        trasElAviso.Visibilidad.Triaje.Should().BeTrue();
        (await PedirAsync()).Lecturas.Should().Be(0, "una vez por aviso, no por consulta");

        await using (var otroCircuito = CrearContexto(_tenant))
            await otroCircuito.AsignacionesCartera.Where(c => c.UsuarioId == usuarioId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.VigenciaHasta, ahora));
        (await PedirAsync()).Visibilidad.Triaje.Should().BeTrue("el instrumento: sin volver a comprobar, el alcance memoizado sigue valiendo");

        await acceso.RevalidarAsync();
        (await PedirAsync()).Visibilidad.Triaje.Should().BeFalse("el aviso ya no se lee con la cartera cerrada");
    }

    private sealed class ContadorDeLecturas : DbCommandInterceptor
    {
        private int _lecturas;

        public int Lecturas => Volatile.Read(ref _lecturas);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _lecturas);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
    /// <summary>
    /// Otorga cartera de GestorCae sobre <paramref name="clienteId"/> y
    /// resuelve ObtenerEmpresaIdsVisiblesAsync — mismo mecanismo de F1 que
    /// MemoizacionAlcanceDatosTests. Solo puede llamarse UNA vez por test:
    /// crea la operación raíz del tenant, que es única por (tenant,servicio).
    /// </summary>
    private async Task<IReadOnlyList<Guid>?> ResolverEmpresaIdsParaGestorConCarteraAsync(Guid clienteId)
    {
        var usuarioId = await OtorgarCarteraAsync(clienteId);
        return await ResolverEmpresaIdsParaUsuarioAsync(usuarioId);
    }

    private async Task<IReadOnlyList<Guid>?> ResolverSubcontrataIdsParaGestorConCarteraAsync(Guid clienteId, IReadOnlyList<Guid> empresaIdsVisibles)
    {
        _ = empresaIdsVisibles; // el servicio resuelve sus propios EmpresaIds internamente; se recibe por claridad del escenario
        var usuarioId = await OtorgarCarteraAsync(clienteId);
        return await ResolverSubcontrataIdsParaUsuarioAsync(usuarioId);
    }

    private async Task<IReadOnlyList<Guid>?> ResolverEmpresaIdsParaUsuarioAsync(Guid usuarioId)
    {
        await using var contexto = CrearContexto(_tenant);
        var servicio = new AlcanceDatosService(
            contexto, new CurrentUserServiceFalso(usuarioId, "GestorCae", tenantOrigenId: _tenant),
            new TenantActualAmbiental { TenantId = _tenant }, new SesionPrivilegiadaAusente());

        return await servicio.ObtenerEmpresaIdsVisiblesAsync();
    }

    private async Task<IReadOnlyList<Guid>?> ResolverSubcontrataIdsParaUsuarioAsync(Guid usuarioId)
    {
        await using var contexto = CrearContexto(_tenant);
        var servicio = new AlcanceDatosService(
            contexto, new CurrentUserServiceFalso(usuarioId, "GestorCae", tenantOrigenId: _tenant),
            new TenantActualAmbiental { TenantId = _tenant }, new SesionPrivilegiadaAusente());

        return await servicio.ObtenerSubcontrataIdsVisiblesAsync();
    }

    private async Task<Guid> OtorgarCarteraAsync(Guid clienteId)
    {
        await using var contexto = CrearContexto(_tenant);
        var usuarioId = Guid.NewGuid();
        var ahora = DateTime.UtcNow;

        // La cartera es siempre el Tenant entero (D-7): el alcance de un solo Cliente empresarial se acota en la operación.
        var acotada = AsignacionOperacion.Interna(_tenant, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(clienteId), ahora, null, ahora);
        contexto.AsignacionesOperacion.Add(acotada);
        contexto.AsignacionesCartera.Add(AsignacionCartera.Interna(
            acotada, usuarioId, AmbitoAsignacion.Universal, ahora, null, ahora));

        await contexto.SaveChangesAsync();
        return usuarioId;
    }

    private CaeManagerDbContext CrearContexto(Guid tenantId, params IInterceptor[] interceptores)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenantId };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors([new TenantSelladoInterceptor(tenantActual), .. interceptores])
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
