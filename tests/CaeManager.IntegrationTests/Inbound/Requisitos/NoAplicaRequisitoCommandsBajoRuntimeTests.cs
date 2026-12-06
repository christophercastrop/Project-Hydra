using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.EditarNoAplicaRequisito;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.MarcarNoAplicaRequisito;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Requisitos;

/// <summary>
/// B-16 bajo <c>cae_app_runtime</c> con contexto firmado: los Commands de «No aplica» escriben en <c>ExcepcionesRequisito</c>
/// con los permisos de columna de la migración <c>AnadeEsquemaRequisitosOla1</c>. Marcar crea la fila con inicio hoy, Editar
/// cambia solo columnas concedidas, retirar es editar con fin hoy, otro Tenant TCE no ve ni edita la fila, y la base rechaza un
/// «No aplica» N1 aunque se salte el dominio.
/// </summary>
public class NoAplicaRequisitoCommandsBajoRuntimeTests : IAsyncLifetime
{
    // Un solo reloj para la siembra y los handlers: una ejecución que cruce la medianoche de Madrid no cambia de «hoy».
    private static readonly TimeProvider Reloj = new RelojFijo(DateTimeOffset.UtcNow);
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy(Reloj);

    private static readonly AtributosRequisito Basicos = new(
        OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, VigenciaMeses: null, ToleranciaDias: null,
        BloqueaAcceso: true, Criterio: null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
        AmbitoDocumentoRequisito.GeneralTec);

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tceX = new("Tenant TCE X");
    private readonly Tenant _tceY = new("Tenant TCE Y");
    private readonly Guid _usuarioX = Guid.NewGuid();
    private readonly Guid _usuarioY = Guid.NewGuid();
    private Guid _contrato;
    private Guid _requisitoN2;
    private Guid _requisitoN1;
    private Guid _respaldo;

    public async Task InitializeAsync()
    {
        await using var contexto = Contexto(_tceX.Id);
        contexto.Tenants.AddRange(_tceX, _tceY);
        var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
        Cuenta(contexto, _usuarioX, _tceX.Id, roles[Roles.GestorCae]);
        Cuenta(contexto, _usuarioY, _tceY.Id, roles[Roles.GestorCae]);
        var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
        var contratista = new Empresa("Empresa contratista", "B10380194");
        contexto.Empresas.AddRange(cliente, contratista);
        var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo");
        contexto.Centros.Add(centro);
        var tipo = new TipoDocumento("Formación del puesto", null, false, 0, AmbitoAplicacion.Trabajador);
        var legal = new TipoDocumento("Formación en prevención", null, false, 1, AmbitoAplicacion.Trabajador);
        var tipoRespaldo = new TipoDocumento("Respaldo de excepción", null, false, 2, AmbitoAplicacion.Empresa);
        contexto.TiposDocumento.AddRange(tipo, legal, tipoRespaldo);
        var baseN1 = new RequisitoBase("b16-n1", "Base N1", "Norma", NivelExigencia.N1);
        var baseN2 = new RequisitoBase("b16-n2", "Base N2", "Convenio", NivelExigencia.N2);
        contexto.CatalogoRequisitosBase.AddRange(baseN1, baseN2);
        await contexto.SaveChangesAsync();

        var plantilla = PlantillaRequisitos.ParaCentro(centro.Id);
        var n2 = plantilla.AnadirRequisito(tipo, baseN2, Basicos with { Origen = OrigenRequisito.Convenio });
        var n1 = plantilla.AnadirRequisito(legal, baseN1, Basicos with { Origen = OrigenRequisito.LegalN1 });
        contexto.PlantillasRequisitos.Add(plantilla);
        var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, Hoy.AddDays(-10), null, null);
        contexto.ContratosAcceso.Add(contrato);
        var respaldo = Documento.DeEmpresa(cliente.Id, tipoRespaldo.Id, Hoy, VigenciaDocumento.NoCaduca, "respaldo.pdf");
        contexto.Documentos.Add(respaldo);
        await contexto.SaveChangesAsync();
        (_contrato, _requisitoN2, _requisitoN1, _respaldo) = (contrato.Id, n2.Id, n1.Id, respaldo.Id);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Marcar_editar_y_retirar_bajo_el_runtime_escriben_la_fila_y_otro_Tenant_no_la_ve()
    {
        var trabajador = Guid.NewGuid();
        Guid excepcionId;
        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
            var marcado = await Marcar(contexto).Handle(
                new MarcarNoAplicaRequisitoCommand(_contrato, _requisitoN2, trabajador, "No usará la máquina", "Ana Ruiz",
                    "Directora de PRL", _respaldo),
                CancellationToken.None);
            marcado.EsExitoso.Should().BeTrue(marcado.Error.Mensaje);
            excepcionId = marcado.Valor;
        }

        ExcepcionRequisito guardada;
        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            guardada = await contexto.ExcepcionesRequisito.AsNoTracking().SingleAsync(e => e.Id == excepcionId);
            guardada.VigenteDesde.Should().Be(Hoy);
            guardada.VigenteHasta.Should().BeNull();
            guardada.SujetoId.Should().Be(trabajador);
            guardada.NivelOrigenRequisito.Should().Be(NivelExigencia.N2);

            var editado = await Editar(contexto).Handle(
                new EditarNoAplicaRequisitoCommand(excepcionId, guardada.Version, "Solo acompaña", "Ana Ruiz", "Directora de PRL",
                    _respaldo, Hoy.AddDays(30)),
                CancellationToken.None);
            editado.EsExitoso.Should().BeTrue(editado.Error.Mensaje);
        }

        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            var editada = await contexto.ExcepcionesRequisito.AsNoTracking().SingleAsync(e => e.Id == excepcionId);
            editada.Motivo.Should().Be("Solo acompaña");
            editada.VigenteHasta.Should().Be(Hoy.AddDays(30));
            editada.VigenteDesde.Should().Be(Hoy, "editar no cambia el inicio (Q11)");
            editada.Version.Should().NotBe(guardada.Version);

            var retirado = await Editar(contexto).Handle(
                new EditarNoAplicaRequisitoCommand(excepcionId, editada.Version, "Solo acompaña", "Ana Ruiz", "Directora de PRL",
                    _respaldo, Hoy),
                CancellationToken.None);
            retirado.EsExitoso.Should().BeTrue(retirado.Error.Mensaje);
        }

        Guid versionReal;
        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            var retirada = await contexto.ExcepcionesRequisito.AsNoTracking().SingleAsync(e => e.Id == excepcionId);
            retirada.VigenteHasta.Should().Be(Hoy, "retirar es editar con fin hoy (D-23)");
            versionReal = retirada.Version;
        }

        await using (var contexto = Contexto(_tceY.Id, _usuarioY))
        {
            (await contexto.ExcepcionesRequisito.IgnoreQueryFilters().CountAsync()).Should().Be(0, "RLS, sin el filtro de EF");
            var ajeno = await Editar(contexto).Handle(
                new EditarNoAplicaRequisitoCommand(excepcionId, versionReal, "Intento", "Otro", "Otro", _respaldo, Hoy),
                CancellationToken.None);
            ajeno.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.NoEncontrado.Codigo, "el Tenant Y no ve el «No aplica» del X");
        }
    }

    [Fact]
    public async Task Marcar_sobre_un_requisito_N1_falla_en_el_Command_y_la_base_lo_rechaza_aunque_se_salte_el_dominio()
    {
        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            var resultado = await Marcar(contexto).Handle(
                new MarcarNoAplicaRequisitoCommand(_contrato, _requisitoN1, null, "Motivo", "Ana Ruiz", "Directora de PRL", _respaldo),
                CancellationToken.None);
            resultado.EsFallido.Should().BeTrue();
            (await contexto.ExcepcionesRequisito.CountAsync()).Should().Be(0);

            var fallo = await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO "ExcepcionesRequisito"
                    ("Id", "TenantId", "ContratoAccesoId", "RequisitoId", "NivelOrigenRequisito", "Motivo", "AutorizadoPorNombre",
                     "AutorizadoPorCargo", "DocumentoRespaldoId", "MarcadoPorUsuarioId", "VigenteDesde", "Version", "CreadoEnUtc", "EstaEliminado")
                VALUES (gen_random_uuid(), {0}, {1}, {2}, 'N1', 'Motivo', 'Ana Ruiz', 'Cargo', {3}, {4}, {5}, gen_random_uuid(), now(), false)
                """, _tceX.Id, _contrato, _requisitoN1, _respaldo, _usuarioX, Hoy)).Should().ThrowAsync<PostgresException>();

            fallo.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
            fallo.Which.ConstraintName.Should().Be("CK_ExcepcionesRequisito_NuncaN1");
        }
    }

    private MarcarNoAplicaRequisitoCommandHandler Marcar(CaeManagerDbContext contexto) =>
        new(new ContratoAccesoRepository(contexto), new ExcepcionRequisitoRepository(contexto), contexto, contexto, contexto,
            new AlcanceDatosServiceFalso(), contexto, new CurrentUserServiceFalso(_usuarioX, Roles.GestorCae, tenantOrigenId: _tceX.Id),
            Reloj, new AutorizacionQuePermite());

    private static EditarNoAplicaRequisitoCommandHandler Editar(CaeManagerDbContext contexto) =>
        new(new ExcepcionRequisitoRepository(contexto), new ContratoAccesoRepository(contexto), contexto, new AlcanceDatosServiceFalso(),
            contexto, Reloj, new AutorizacionQuePermite());

    private static void Cuenta(CaeManagerDbContext contexto, Guid id, Guid tenantId, Guid rolId)
    {
        contexto.Users.Add(new ApplicationUser
        {
            Id = id,
            TenantId = tenantId,
            UserName = $"{id:N}@caemanager.local",
            NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
            Email = $"{id:N}@caemanager.local",
            NormalizedEmail = $"{id:N}@CAEMANAGER.LOCAL",
            NombreCompleto = "Usuario",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString()
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = rolId });
    }

    // Sin usuario: identidad propietaria (siembra). Con usuario: cae_app_runtime con contexto firmado.
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null)
    {
        ICurrentUserService? usuarioActual = usuario is { } id ? new CurrentUserServiceFalso(id, Roles.GestorCae, tenantOrigenId: tenantId) : null;
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuarioActual is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuarioActual is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }

    private sealed class AutorizacionQuePermite : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
