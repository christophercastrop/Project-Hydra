using CaeManager.Application.Common;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

// Cada prueba parte de una base vacía. Ambos Tenants propietarios tienen contrato, Empresa,
// Trabajador y consentimiento propios. Cada uno participa además en el contrato del otro.
public sealed partial class TurnosInboundTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionDeBaseVacia();
    private readonly Lado _a = new("Organización A", "B10380186");
    private readonly Lado _b = new("Organización B", "B10380194");
    private const string Lectura = "AcotaLecturaInboundATiposPedidos";
    private const string Correccion = "AnadeCorreccionEvidenciasInbound";

    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task G4_02_Conserva_las_lecturas_de_personas_y_separa_los_dos_Tenants_propietarios()
    {
        await using var db = Contexto();
        await PrepararAsync(db, Lectura);
        var anterior = await CatalogoAsync(db);
        await MigrarAsync(db, Correccion);
        await AislamientoAsync();
        (await db.Database.SqlQuery<bool>($"""
            SELECT to_regprocedure('public.app_inbound_documentos_para_indice(uuid)') IS NOT NULL
              AND NOT has_function_privilege('cae_app_runtime','public.app_inbound_documentos_para_indice(uuid)','EXECUTE')
              AND to_regprocedure('public.evidencia_inbound_correccion()') IS NOT NULL
              AND strpos(pg_get_functiondef('public.app_inbound_documentos_del_contrato(uuid,uuid,uuid,uuid)'::regprocedure),
                         'AND NOT d."EsRenuncia" AND d."ArchivoUrl" IS NOT NULL') > 0 AS "Value"
            """).SingleAsync()).Should().BeTrue();
        await VolverAsync(db, Lectura, anterior);
    }

    [Fact]
    public async Task La_apertura_conserva_los_consentimientos_anteriores_sin_deducir_Empresa_ni_ampliar_permisos()
    {
        await using var db = Contexto();
        await PrepararAsync(db, "PreparaCertificadoPosteriorInbound");
        await MigrarAsync(db, "EligeEmpresaYAdmiteEspecificosInbound");
        await AislamientoAsync();
        foreach (var lado in new[] { _a, _b })
        {
            await using var app = Contexto(lado, runtime: true);
            var anterior = await app.ConsentimientosLecturaDocumental.SingleAsync();
            anterior.EmpresaPropiaElegidaId.Should().BeNull();
            anterior.EstaRevocado.Should().BeFalse();
            (await app.Database.SqlQuery<bool>($"""
                SELECT NOT has_column_privilege(current_user,'public."ConsentimientosLecturaDocumental"','EmpresaId','UPDATE')
                   AND NOT EXISTS (SELECT FROM pg_constraint WHERE conrelid='public."Documentos"'::regclass
                                    AND conname='CK_Documentos_TodosGenerales')
                   AND EXISTS (SELECT FROM pg_constraint WHERE conrelid='public."Documentos"'::regclass
                                AND conname='CK_Documentos_DestinatarioCoherente' AND convalidated) AS "Value"
                """).SingleAsync()).Should().BeTrue();
        }
        await ExigirRechazoDelTurnoAsync(db, "PreparaCertificadoPosteriorInbound",
            "La reversión perdería la elección de Empresa o cambiaría una autorización vigente");

        foreach (var lado in new[] { _a, _b })
        {
            await using var app = Contexto(lado, runtime: true);
            (await app.ConsentimientosLecturaDocumental.SingleAsync()).Revocar(lado.Usuario, DateTime.UtcNow);
            await app.SaveChangesAsync();
        }
        await MigrarAsync(db, "PreparaCertificadoPosteriorInbound");
        await AislamientoAsync();
        await MigrarAsync(db, "EligeEmpresaYAdmiteEspecificosInbound");
        foreach (var lado in new[] { _a, _b })
        {
            await using var app = Contexto(lado, runtime: true);
            var conservado = await app.ConsentimientosLecturaDocumental.SingleAsync();
            conservado.EstaRevocado.Should().BeTrue();
            conservado.EmpresaPropiaElegidaId.Should().BeNull();
        }
    }

    [Fact]
    public Task La_eleccion_y_la_apertura_sin_datos_se_pueden_revertir_y_reaplicar() =>
        ComprobarIdaYVueltaAsync("PreparaCertificadoPosteriorInbound", "EligeEmpresaYAdmiteEspecificosInbound",
            "FK_Consentimientos_EmpresaPropia", "IX_Consentimientos_EmpresaPropia", "La Empresa propia elegida no está disponible.");

    private async Task PrepararAsync(CaeManagerDbContext db, string anterior)
    {
        await MigrarAsync(db, anterior);
        db.Tenants.AddRange(_a.Propietario, _b.Propietario);
        await db.SaveChangesAsync();
        await CrearContratoAsync(_a, _b);
        await CrearContratoAsync(_b, _a);
        await AsignarAsync(_a, _b);
        await AsignarAsync(_b, _a);
        await AislamientoAsync();
    }

    private async Task CrearContratoAsync(Lado local, Lado otro)
    {
        await using var db = Contexto(local);
        var empresa = new Empresa("Empresa propia", local.Cif);
        var contraparte = Empresa.CrearComoContraparte("Empresa contraparte", otro.Cif);
        var centro = new Centro(empresa.Id, empresa.Id, "Centro de Trabajo");
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Ana", "Pérez", "12345678Z");
        var tipo = new TipoDocumento("Formación PRL", null, false, 1, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        db.Empresas.AddRange(empresa, contraparte);
        db.Centros.Add(centro);
        db.TiposDocumento.Add(tipo);
        await db.SaveChangesAsync();
        db.Trabajadores.Add(trabajador);
        var contrato = ContratoAcceso.Crear(empresa.Id, centro.Id, contraparte.Id, DiaDeNegocio.Hoy().AddDays(-10), null, null);
        contrato.VincularTenantContratista(otro.Id);
        db.ContratosAcceso.Add(contrato);
        db.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.Inbound, $"cus_{local.Id:N}",
            TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow));
        await db.SaveChangesAsync();
        local.Contrato = contrato;
        local.Trabajador = trabajador.Id;
        local.Tipo = tipo.Id;
    }

    private async Task AsignarAsync(Lado local, Lado otro)
    {
        var consentimiento = ConsentimientoLecturaDocumental.Otorgar(local.Usuario, "v1", DateTime.UtcNow);
        await using (var app = Contexto(local, runtime: true))
        {
            // Esta siembra se ejecuta también antes de EP-6, cuando EmpresaId aún no existe.
            await app.Database.ExecuteSqlAsync($"""
                INSERT INTO public."ConsentimientosLecturaDocumental"
                    ("Id","TenantId","OtorgadoPorUsuarioId","OtorgadoEnUtc","VersionTexto")
                VALUES ({consentimiento.Id},{local.Id},{local.Usuario},{consentimiento.OtorgadoEnUtc},{consentimiento.VersionTexto})
                """);
            app.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(otro.Id, local.Usuario, DateTime.UtcNow));
            app.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                otro.Id, otro.Contrato.Id, otro.Contrato.CentroId, local.Trabajador, local.Usuario, DateTime.UtcNow));
            await app.SaveChangesAsync();
        }

        (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, local.Id)).Should().Be(1);
        // Las trazas carecen de fábrica en el dominio. Conservar todas las FK y los disparadores de la base anterior.
        await using var db = Contexto();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO public."AccesosLecturaInbound"
                ("Id","TenantId","ConsentimientoId","ContratoAccesoId","TenantLectorId","UsuarioId","Tipo","MomentoUtc")
            VALUES ({local.Traza},{local.Id},{consentimiento.Id},{otro.Contrato.Id},{otro.Id},{otro.Usuario},'Listado',now())
            """);
    }

    private async Task AislamientoAsync()
    {
        foreach (var (local, otro) in new[] { (_a, _b), (_b, _a) })
        {
            await using var app = Contexto(local, runtime: true);
            // Sin filtro de EF ni WHERE por TenantId. Si se pierde la RLS, aparecen ambas filas.
            (await app.Database.SqlQuery<string>($"""SELECT current_user::text AS "Value" """).SingleAsync())
                .Should().Be("cae_app_runtime");
            (await app.Database.SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM public."AccesosLecturaInbound" """)
                .ToListAsync()).Should().Equal(local.Traza);
            (await app.Database.SqlQuery<Guid>($"""
                SELECT "UsuarioId" AS "Value" FROM public."AccesosLecturaInbound"
                 WHERE "Tipo" = 'Listado' AND "ContratoAccesoId" = {otro.Contrato.Id} AND "TenantLectorId" = {otro.Id}
                """).SingleAsync()).Should().Be(otro.Usuario);
            (await app.Database.SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM public."ParticipacionesContratoAcceso" """)
                .ToListAsync()).Should().Equal(local.Contrato.Participaciones.Single().Id);
        }
    }

    private static async Task MigrarAsync(CaeManagerDbContext db, string nombre)
    {
        var destino = db.Database.GetMigrations().Single(id => id.EndsWith("_" + nombre, StringComparison.Ordinal));
        await db.GetService<IMigrator>().MigrateAsync(destino);
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().Be(destino);
    }

    private async Task VolverAsync(CaeManagerDbContext db, string anterior, string catalogo)
    {
        await MigrarAsync(db, anterior);
        (await CatalogoAsync(db)).Should().Be(catalogo);
        await AislamientoAsync();
    }

    // Definiciones y permisos efectivos en el catálogo, sin comparar los OID que se regeneran.
    private static Task<string> CatalogoAsync(CaeManagerDbContext db) => db.Database.SqlQuery<string>($"""
        WITH tablas AS (
            SELECT * FROM pg_class WHERE relnamespace = 'public'::regnamespace
              AND relname IN ('VeredictosInbound','Documentos','RequisitosPlantilla','AccesosLecturaInbound','ConsentimientosLecturaDocumental',
                              'Centros','EvidenciasInbound','ParticipacionesContratoAcceso','ParametrosSistema',
                              'ContratosAcceso','RegistrosAcceso','AsignacionesTrabajadorContratoAcceso')
        ), partes(dato) AS (
            SELECT concat_ws('|', p.proowner, p.proacl, pg_get_functiondef(p.oid))
              FROM pg_proc p WHERE p.pronamespace = 'public'::regnamespace AND p.prokind = 'f'
               AND (p.proname LIKE '%inbound%' OR p.proname IN (
                   'app_documento_conserva_destinatario', 'consentimiento_lectura_inmutable', 'app_proteger_suceso_preventivo_centro',
                   'app_proteger_presentes_paralizacion', 'app_comprobar_rectificacion_entrada'))
            UNION ALL SELECT concat_ws('|', t.relname, t.relrowsecurity, t.relforcerowsecurity,
                ARRAY(SELECT x::text FROM unnest(t.relacl) x ORDER BY 1)) FROM tablas t
            UNION ALL SELECT concat_ws('|', t.relname, p.polname, p.polcmd, p.polroles, p.polpermissive,
                pg_get_expr(p.polqual,t.oid), pg_get_expr(p.polwithcheck,t.oid)) FROM tablas t JOIN pg_policy p ON p.polrelid=t.oid
            UNION ALL SELECT concat_ws('|', t.relname, a.attname, a.attnotnull, a.attacl, pg_get_expr(d.adbin,t.oid))
              FROM tablas t JOIN pg_attribute a ON a.attrelid=t.oid
              LEFT JOIN pg_attrdef d ON d.adrelid=t.oid AND d.adnum=a.attnum WHERE a.attnum>0 AND NOT a.attisdropped
            UNION ALL SELECT pg_get_triggerdef(g.oid) FROM tablas t JOIN pg_trigger g ON g.tgrelid=t.oid WHERE NOT g.tgisinternal
            UNION ALL SELECT pg_get_indexdef(i.indexrelid) FROM tablas t JOIN pg_index i ON i.indrelid=t.oid
            UNION ALL SELECT concat_ws('|', t.relname, c.conname, pg_get_constraintdef(c.oid))
              FROM tablas t JOIN pg_constraint c ON c.conrelid=t.oid
        )
        SELECT string_agg(dato, chr(10) ORDER BY dato COLLATE "C") AS "Value" FROM partes
        """).SingleAsync();

    private CaeManagerDbContext Contexto(Lado? local = null, bool runtime = false)
    {
        var actual = new TenantActualAmbiental { TenantId = local?.Id };
        var cadena = runtime ? BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena) : _cadena;
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(cadena, n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        if (local is not null)
        {
            // Solo se escriben las columnas comunes a los turnos de la siembra.
            opciones.ReplaceService<IModelCustomizer, ModeloDeSiembraAnterior>();
            opciones.AddInterceptors(new TenantSelladoInterceptor(actual), new ConcurrenciaOptimistaInterceptor());
            if (runtime)
                opciones.AddInterceptors(new TenantRlsConnectionInterceptor(actual, new SinSeleccion(),
                    new CurrentUserServiceFalso(local.Usuario, Roles.Administrador, tenantOrigenId: local.Id),
                    BaseDatosPostgresDePruebas.FirmanteContextoRls));
        }
        return new(opciones.Options, new EphemeralDataProtectionProvider(), actual);
    }

    private sealed class ModeloDeSiembraAnterior(ModelCustomizerDependencies dependencias) : ModelCustomizer(dependencias)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            modelBuilder.Entity<Centro>().Ignore(c => c.ViaAlta);
            var contrato = modelBuilder.Entity<ContratoAcceso>();
            var operacion = contrato.Metadata.FindProperty(nameof(ContratoAcceso.OperacionAltaId))!;
            contrato.Metadata.RemoveIndex(operacion.GetContainingIndexes().Single());
            modelBuilder.Entity<AsignacionTrabajadorContratoAcceso>().Ignore(a => a.FinPorCierre);
            contrato.Ignore(c => c.InicioGeneralSiAcotado).Ignore(c => c.FinGeneralSiAcotado);
            contrato.Ignore(c => c.OperacionAltaId).Ignore(c => c.PosicionAlta).Ignore(c => c.HuellaAlta);
        }
    }

    private sealed class SinSeleccion : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }

    private sealed class Lado(string nombre, string cif)
    {
        public Tenant Propietario { get; } = new(nombre);
        public string Cif { get; } = cif;
        public Guid Id => Propietario.Id;
        public Guid Usuario { get; } = Guid.NewGuid();
        public Guid Traza { get; } = Guid.NewGuid();
        public Guid Trabajador { get; set; }
        public Guid Tipo { get; set; }
        public ContratoAcceso Contrato { get; set; } = null!;
    }
}
