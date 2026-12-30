using CaeManager.Domain.Common;
using CaeManager.Application.Auditoria;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.PaqueteDocumental;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests;

/// <summary>
/// RegistroAccesoDocumentoSensibleService (DEC-36, REC-099) depende del
/// catálogo real de TipoDocumento (con su Sensibilidad ya clasificada por
/// TipoDocumentoSeedData) y de RLS sobre la tabla nueva — se prueba contra
/// Postgres real, mismo criterio que VerificacionIaDocumentoServiceTests.
/// </summary>
public class RegistroAccesoDocumentoSensibleServiceTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private CaeManagerDbContext _dbContext = null!;
    private TenantActualAmbiental _tenantActual = null!;
    private Empresa _empresa = null!;

    public async Task InitializeAsync()
    {
        _tenantActual = new TenantActualAmbiental { TenantId = TenantSeedData.IdPorDefecto };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(_tenantActual))
            .Options;

        _dbContext = new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), _tenantActual);
        await _dbContext.Database.MigrateAsync();

        _empresa = new Empresa("Ibertec S.A.");
        _dbContext.Empresas.Add(_empresa);
        await _dbContext.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await _dbContext.Database.EnsureDeletedAsync();
        await _dbContext.DisposeAsync();
    }

    private RegistroAccesoDocumentoSensibleService CrearServicio(ActorAuditoria actor) =>
        new(_dbContext, _dbContext, new ActorAuditoriaFalso(actor),
            new RegistroAccesoDocumentoSensibleRepository(_dbContext, NullLogger<RegistroAccesoDocumentoSensibleRepository>.Instance));

    private async Task<TipoDocumento> TipoConSensibilidadAsync(SensibilidadDocumental sensibilidad) =>
        await _dbContext.TiposDocumento.FirstAsync(t => t.Sensibilidad == sensibilidad);

    private Documento CrearDocumentoDeEmpresa(Guid tipoDocumentoId) =>
        Documento.DeEmpresa(_empresa.Id, tipoDocumentoId, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca, "archivo.pdf");

    /// <summary>
    /// La pantalla de auditoría enseña el nombre del Tipo de documento en vez del
    /// GUID (revisión UX pre-piloto, D.1): la consulta lo resuelve en lote contra
    /// Documentos y TiposDocumento, con sus filtros normales. Un documento dado de
    /// baja deja de leerse y su fila se queda sin título, sin
    /// IgnoreQueryFilters() que amplíe lo que ve quien consulta.
    /// </summary>
    [Fact]
    public async Task La_consulta_de_accesos_trae_el_titulo_del_documento_y_ninguno_si_esta_dado_de_baja()
    {
        var tipo = await TipoConSensibilidadAsync(SensibilidadDocumental.CategoriaEspecialSalud);
        var vigente = CrearDocumentoDeEmpresa(tipo.Id);
        var dadoDeBaja = CrearDocumentoDeEmpresa(tipo.Id);
        _dbContext.Documentos.AddRange(vigente, dadoDeBaja);
        await _dbContext.SaveChangesAsync();

        var servicio = CrearServicio(ActorAuditoria.Normal(Guid.NewGuid()));
        await servicio.RegistrarSiSensibleAsync(vigente.Id, TipoAccesoDocumentoSensible.Apertura);
        await servicio.RegistrarSiSensibleAsync(dadoDeBaja.Id, TipoAccesoDocumentoSensible.Apertura);

        dadoDeBaja.MarcarComoEliminado(Guid.NewGuid());
        await _dbContext.SaveChangesAsync();

        var resultado = await new CaeManager.Application.Auditoria.Queries.ObtenerAccesosDocumentosSensiblesQueryHandler(
                _dbContext, _dbContext, _dbContext, [])
            .Handle(new CaeManager.Application.Auditoria.Queries.ObtenerAccesosDocumentosSensiblesQuery(), CancellationToken.None);

        resultado.Elementos.Should().HaveCount(2, "control del instrumento: los dos accesos quedaron registrados");
        resultado.Elementos.Single(e => e.DocumentoId == vigente.Id).DocumentoTitulo.Should().Be(tipo.Nombre);
        resultado.Elementos.Single(e => e.DocumentoId == dadoDeBaja.Id).DocumentoTitulo.Should().BeNull();
    }

    private RegistroAccesoDocumentoSensibleService CrearServicioConSenal(
        ActorAuditoria actor, CaeManager.Application.Seguridad.Incidentes.ISenalesIncidenteSeguridad senales) =>
        new(_dbContext, _dbContext, new ActorAuditoriaFalso(actor),
            new RegistroAccesoDocumentoSensibleRepository(_dbContext, NullLogger<RegistroAccesoDocumentoSensibleRepository>.Instance),
            senalesIncidente: senales, tenantActual: _tenantActual);

    /// <summary>Cuenta los avisos de Documento sensible abierto a la señal de extracción masiva.</summary>
    private sealed class SenalesQueCuentan : CaeManager.Application.Seguridad.Incidentes.ISenalesIncidenteSeguridad
    {
        public int DocumentosSensiblesAbiertos { get; private set; }

        public Task DocumentoSensibleAbiertoAsync(Guid actorRealUsuarioId, Guid? tenantId, CancellationToken ct = default)
        {
            DocumentosSensiblesAbiertos++;
            return Task.CompletedTask;
        }

        public Task InicioSesionNoReconocidoAsync(Guid usuarioId, Guid tenantPropietarioId, bool teniaContrasena, CancellationToken ct = default) =>
            Task.CompletedTask;
        public Task ExportacionAsync(Guid actorRealUsuarioId, Guid? tenantId, int filas, CancellationToken ct = default) => Task.CompletedTask;
        public Task AccesoAOtroTenantRechazadoAsync(Guid usuarioId, Guid tenantOrigenId, Guid tenantObjetivoId, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private async Task<List<RegistroAccesoDocumentoSensible>> RegistrosDeAsync(Guid documentoId) =>
        await _dbContext.RegistrosAccesoDocumentoSensible.AsNoTracking().Where(r => r.DocumentoId == documentoId).ToListAsync();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Las_confirmaciones_y_aperturas_del_zip_se_deshacen_juntas_y_no_se_duplican_al_perder_el_commit(bool fallarEnConfirmaciones)
    {
        var tipo = await TipoConSensibilidadAsync(SensibilidadDocumental.CategoriaEspecialSalud);
        var uno = CrearDocumentoDeEmpresa(tipo.Id);
        var dos = CrearDocumentoDeEmpresa(tipo.Id);
        _dbContext.Documentos.AddRange(uno, dos);
        await _dbContext.SaveChangesAsync();

        var perdida = new PerdidaDeRespuestaDelCommit();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.EnableRetryOnFailure())
            .AddInterceptors(new TenantSelladoInterceptor(_tenantActual), new FalloEnElSegundoRegistro(fallarEnConfirmaciones), perdida);
        await using var contexto = new CaeManagerDbContext(opciones.Options, new EphemeralDataProtectionProvider(), _tenantActual);
        var actor = new ActorAuditoria(Guid.NewGuid(), Guid.NewGuid(), TipoViaAcceso.OperacionDelegada, Guid.NewGuid());
        var identidad = new ActorAuditoriaFalso(actor);
        var firmas = new RegistroConfirmacionFirma(identidad,
            new RegistroAccesoDatoSensibleRepository(contexto, NullLogger<RegistroAccesoDatoSensibleRepository>.Instance));
        var senales = new SenalesQueCuentan();
        var aperturas = new RegistroAccesoDocumentoSensibleService(contexto, contexto, identidad,
            new RegistroAccesoDocumentoSensibleRepository(contexto, NullLogger<RegistroAccesoDocumentoSensibleRepository>.Instance),
            senales, _tenantActual);
        var revision = new RevisionFirmas([new(uno.Id, "a", "Firma externa", null), new(dos.Id, "b", "Firma externa", null)]);
        Task<bool> DescargarAsync() => RegistroSalidaPaquete.RegistrarAsync(new TransaccionDeComando(contexto),
            aperturas, [uno.Id, dos.Id], revision, async revisada =>
            {
                await firmas.RegistrarAsync(revisada, RegistroConfirmacionFirma.ViaZipEmpresa, _empresa.Id, actor, default);
                return true;
            }, default);

        var consultas = _dbContext.RegistrosAuditoria.AsNoTracking().Where(r =>
            r.Accion == RegistroAuditoria.AccionSalidaConfirmada && (r.EntidadId == uno.Id || r.EntidadId == dos.Id));
        Func<Task> descargar = () => DescargarAsync();
        await descargar.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage(fallarEnConfirmaciones ? "Fallo en la segunda confirmación" : "Fallo en la segunda apertura");
        (await consultas.CountAsync()).Should().Be(0);
        (await RegistrosDeAsync(uno.Id)).Should().BeEmpty();
        (await RegistrosDeAsync(dos.Id)).Should().BeEmpty();
        senales.DocumentosSensiblesAbiertos.Should().Be(0);

        (await DescargarAsync()).Should().BeTrue();
        perdida.Provocada.Should().BeTrue();
        perdida.IntentosDeConfirmacion.Should().Be(1);
        var filas = await consultas.ToListAsync();
        filas.Select(f => f.EntidadId).Should().BeEquivalentTo(new[] { uno.Id, dos.Id });
        filas.Should().OnlyContain(f => f.ActorRealUsuarioId == actor.ActorRealUsuarioId && f.UsuarioId == actor.UsuarioSimuladoId
            && f.ViaAcceso == TipoViaAccesoAuditoria.OperacionDelegada && f.ViaAccesoId == actor.ViaAccesoId);
        (await RegistrosDeAsync(uno.Id)).Should().ContainSingle();
        (await RegistrosDeAsync(dos.Id)).Should().ContainSingle();
        senales.DocumentosSensiblesAbiertos.Should().Be(2);
    }

    private sealed class FalloEnElSegundoRegistro(bool enConfirmaciones) : SaveChangesInterceptor
    {
        private int _registros;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var cambios = eventData.Context!.ChangeTracker;
            var guarda = enConfirmaciones
                ? cambios.Entries<RegistroAuditoria>().Any(e => e.State == EntityState.Added
                    && e.Entity.Accion == RegistroAuditoria.AccionSalidaConfirmada)
                : cambios.Entries<RegistroAccesoDocumentoSensible>().Any(e => e.State == EntityState.Added);
            if (guarda && ++_registros == 2)
                throw new InvalidOperationException(enConfirmaciones ? "Fallo en la segunda confirmación" : "Fallo en la segunda apertura");
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>
    /// D-49, opción C, contra la base: cada acceso del visor de Revisión IA a un Documento sensible deja una fila de tipo
    /// Revisión IA, igual que cada Apertura, y cuenta para la señal de extracción masiva. Las Aperturas no cambian.
    /// </summary>
    [Fact]
    public async Task Cada_acceso_por_Revision_IA_deja_su_fila_y_avisa_a_la_senal_igual_que_cada_Apertura()
    {
        var tipo = await TipoConSensibilidadAsync(SensibilidadDocumental.CategoriaEspecialSalud);
        var documento = CrearDocumentoDeEmpresa(tipo.Id);
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();
        var marta = Guid.NewGuid();
        var senales = new SenalesQueCuentan();
        var servicio = CrearServicioConSenal(ActorAuditoria.Normal(marta), senales);

        await servicio.RegistrarSiSensibleAsync(documento.Id, TipoAccesoDocumentoSensible.RevisionIa);
        await servicio.RegistrarSiSensibleAsync(documento.Id, TipoAccesoDocumentoSensible.RevisionIa);
        await servicio.RegistrarSiSensibleAsync(documento.Id, TipoAccesoDocumentoSensible.Apertura);
        await servicio.RegistrarSiSensibleAsync(documento.Id, TipoAccesoDocumentoSensible.Apertura);

        var registros = await RegistrosDeAsync(documento.Id);
        registros.Where(r => r.TipoAcceso == TipoAccesoDocumentoSensible.RevisionIa).Should().HaveCount(2, "dos GET seguidos, dos filas")
            .And.OnlyContain(r => r.UsuarioId == marta);
        registros.Count(r => r.TipoAcceso == TipoAccesoDocumentoSensible.Apertura).Should().Be(2, "la Apertura no cambia");
        senales.DocumentosSensiblesAbiertos.Should().Be(4, "cada acceso cuenta para la señal de extracción masiva");
    }

    /// <summary>Dos revisiones pendientes del mismo Documento: cada acceso, a una u otra, deja su fila.</summary>
    [Fact]
    public async Task Con_dos_revisiones_pendientes_del_mismo_Documento_cada_acceso_deja_su_fila()
    {
        var tipo = await TipoConSensibilidadAsync(SensibilidadDocumental.CategoriaEspecialSalud);
        var documento = CrearDocumentoDeEmpresa(tipo.Id);
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();
        _dbContext.RevisionesIaDocumento.AddRange(
            RevisionIaDocumento.Crear(documento.Id, 50, null, null, null, null, "Confianza baja (50%)"),
            RevisionIaDocumento.Crear(documento.Id, 40, null, null, null, null, "Confianza baja (40%)"));
        await _dbContext.SaveChangesAsync();
        var servicio = CrearServicioConSenal(ActorAuditoria.Normal(Guid.NewGuid()), new SenalesQueCuentan());

        for (var i = 0; i < 3; i++)
            await servicio.RegistrarSiSensibleAsync(documento.Id, TipoAccesoDocumentoSensible.RevisionIa);

        (await RegistrosDeAsync(documento.Id)).Count(r => r.TipoAcceso == TipoAccesoDocumentoSensible.RevisionIa)
            .Should().Be(3, "cada acceso deja su fila, sea de la revisión que sea");
    }

    [Fact]
    public async Task La_Revision_IA_de_un_Documento_no_sensible_no_deja_fila()
    {
        var tipo = await TipoConSensibilidadAsync(SensibilidadDocumental.SinDatosPersonales);
        var documento = CrearDocumentoDeEmpresa(tipo.Id);
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        await CrearServicio(ActorAuditoria.Normal(Guid.NewGuid()))
            .RegistrarSiSensibleAsync(documento.Id, TipoAccesoDocumentoSensible.RevisionIa);

        (await RegistrosDeAsync(documento.Id)).Should().BeEmpty();
    }
    [Fact]
    public async Task Registra_el_acceso_cuando_el_tipo_revela_salud()
    {
        var tipo = await TipoConSensibilidadAsync(SensibilidadDocumental.CategoriaEspecialSalud);
        var documento = CrearDocumentoDeEmpresa(tipo.Id);
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var usuarioId = Guid.NewGuid();
        var servicio = CrearServicio(ActorAuditoria.Normal(usuarioId));

        await servicio.RegistrarSiSensibleAsync(documento.Id, TipoAccesoDocumentoSensible.Apertura);

        var registros = await _dbContext.RegistrosAccesoDocumentoSensible.Where(r => r.DocumentoId == documento.Id).ToListAsync();
        registros.Should().ContainSingle();
        registros[0].Sensibilidad.Should().Be(SensibilidadDocumental.CategoriaEspecialSalud);
        registros[0].TipoAcceso.Should().Be(TipoAccesoDocumentoSensible.Apertura);
        registros[0].UsuarioId.Should().Be(usuarioId);
        registros[0].EsPrivilegiado.Should().BeFalse();
    }

    [Fact]
    public async Task Registra_el_acceso_cuando_el_tipo_tiene_datos_personales_sin_ser_de_salud()
    {
        var tipo = await TipoConSensibilidadAsync(SensibilidadDocumental.DatosPersonales);
        var documento = CrearDocumentoDeEmpresa(tipo.Id);
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var servicio = CrearServicio(ActorAuditoria.Normal(Guid.NewGuid()));

        await servicio.RegistrarSiSensibleAsync(documento.Id, TipoAccesoDocumentoSensible.Apertura);

        (await _dbContext.RegistrosAccesoDocumentoSensible.CountAsync(r => r.DocumentoId == documento.Id)).Should().Be(1);
    }

    /// <summary>
    /// Control negativo del criterio 4 (HO-099-01 § 13/14): un Documento sin
    /// datos personales NO genera fila. Sin el control positivo de arriba,
    /// este test pasaría también si el registro estuviera roto del todo.
    /// </summary>
    [Fact]
    public async Task No_registra_el_acceso_cuando_el_tipo_no_tiene_datos_personales()
    {
        var tipo = await TipoConSensibilidadAsync(SensibilidadDocumental.SinDatosPersonales);
        var documento = CrearDocumentoDeEmpresa(tipo.Id);
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var servicio = CrearServicio(ActorAuditoria.Normal(Guid.NewGuid()));

        await servicio.RegistrarSiSensibleAsync(documento.Id, TipoAccesoDocumentoSensible.Apertura);

        (await _dbContext.RegistrosAccesoDocumentoSensible.CountAsync(r => r.DocumentoId == documento.Id)).Should().Be(0);
    }

    /// <summary>
    /// Documento no resoluble (baja física, caso raro): se registra igual
    /// con la categoría más protectora en vez de perder el acceso en
    /// silencio (riesgo #3 del handoff: "registrar de menos... miente por
    /// omisión, que es peor que no tenerlo").
    /// </summary>
    [Fact]
    public async Task Registra_con_la_categoria_mas_protectora_cuando_el_documento_no_se_puede_resolver()
    {
        var documentoIdInexistente = Guid.NewGuid();
        var servicio = CrearServicio(ActorAuditoria.Normal(Guid.NewGuid()));

        await servicio.RegistrarSiSensibleAsync(documentoIdInexistente, TipoAccesoDocumentoSensible.Apertura);

        var registro = await _dbContext.RegistrosAccesoDocumentoSensible.SingleAsync(r => r.DocumentoId == documentoIdInexistente);
        registro.Sensibilidad.Should().Be(SensibilidadDocumental.CategoriaEspecialSalud);
    }

    /// <summary>
    /// El servicio entrega al repositorio un registro de vía privilegiada con la sesión,
    /// que es lo que hace al repositorio ir por la función de la base. Se captura el
    /// registro en vez de leer la fila: este contexto es del propietario, sin contexto RLS
    /// firmado, y la función no escribe sin él. La fila real, escrita bajo
    /// <c>cae_app_soporte</c>, la prueba <c>RegistroAccesoDocumentoSensiblePorSoporteBajoRuntimeTests</c>.
    /// </summary>
    [Fact]
    public async Task Registra_via_privilegiada_cuando_el_actor_opera_bajo_sesion_privilegiada()
    {
        var tipo = await TipoConSensibilidadAsync(SensibilidadDocumental.CategoriaEspecialSalud);
        var documento = CrearDocumentoDeEmpresa(tipo.Id);
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var sesionId = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var repositorio = new RepositorioQueCaptura();
        var servicio = new RegistroAccesoDocumentoSensibleService(
            _dbContext, _dbContext,
            new ActorAuditoriaFalso(new ActorAuditoria(actor, null, TipoViaAcceso.SesionPrivilegiada, sesionId)),
            repositorio);

        await servicio.RegistrarSiSensibleAsync(documento.Id, TipoAccesoDocumentoSensible.Apertura);

        var registro = repositorio.Registros.Should().ContainSingle().Subject;
        registro.DocumentoId.Should().Be(documento.Id);
        registro.EsPrivilegiado.Should().BeTrue();
        registro.ViaAcceso.Should().Be(TipoViaAccesoAuditoria.SesionPrivilegiada);
        registro.ViaAccesoId.Should().Be(sesionId);
        registro.ActorRealUsuarioId.Should().Be(actor);
    }

    private sealed class RepositorioQueCaptura : IRegistroAccesoDocumentoSensibleRepository
    {
        public List<RegistroAccesoDocumentoSensible> Registros { get; } = [];

        public Task<bool> GuardarAsync(RegistroAccesoDocumentoSensible registro, CancellationToken cancellationToken = default)
        {
            Registros.Add(registro);
            return Task.FromResult(true);
        }
    }

    /// <summary>
    /// P41c: el acceso a un documento con datos de salud también conserva QUÉ
    /// CLASE de actor lo abrió. Eje ortogonal a la vía.
    ///
    /// <para>
    /// Hoy los procesos automáticos no se registran en esta tabla a propósito
    /// (DEC-36, ver la entidad), así que este test no describe un flujo real:
    /// fija el <b>mecanismo</b> —si el ámbito declara <c>Sistema</c>, la fila lo
    /// dice en vez de hacerse pasar por una persona— para el día en que un
    /// proceso o un tercero con clave de API llegue a este registro.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Registra_al_actor_como_Persona_o_como_Sistema_segun_quien_accede()
    {
        var tipo = await TipoConSensibilidadAsync(SensibilidadDocumental.CategoriaEspecialSalud);

        var deLaPersona = CrearDocumentoDeEmpresa(tipo.Id);
        var delBarrido = CrearDocumentoDeEmpresa(tipo.Id);
        _dbContext.Documentos.AddRange(deLaPersona, delBarrido);
        await _dbContext.SaveChangesAsync();

        // El MISMO actor con identidad resuelta en los dos: lo único que cambia
        // es el ámbito declarado, así que un resultado igual en ambos no podría
        // explicarse por "el barrido no traía usuario".
        var servicio = CrearServicio(ActorAuditoria.Normal(Guid.NewGuid()));

        await servicio.RegistrarSiSensibleAsync(deLaPersona.Id, TipoAccesoDocumentoSensible.Apertura);

        using (AmbitoActorAuditoria.EstablecerSistema())
        {
            await servicio.RegistrarSiSensibleAsync(delBarrido.Id, TipoAccesoDocumentoSensible.Apertura);
        }

        (await _dbContext.RegistrosAccesoDocumentoSensible.SingleAsync(r => r.DocumentoId == deLaPersona.Id))
            .TipoActor.Should().Be(TipoActorAuditoria.Persona);

        (await _dbContext.RegistrosAccesoDocumentoSensible.SingleAsync(r => r.DocumentoId == delBarrido.Id))
            .TipoActor.Should().Be(TipoActorAuditoria.Sistema,
                "el ámbito declarado manda sobre la identidad que hubiera resuelta");
    }

    /// <summary>
    /// RLS (HO-099-01 § 9): un tenant distinto no ve las filas del primero.
    ///
    /// <para>
    /// <b>Se lee con <c>cae_app_runtime</c>, no con el DbContext del test, y
    /// esa es la mitad que da valor a la prueba.</b> Hasta HO-099-02 este test
    /// consultaba <c>_dbContext</c> cambiando <c>_tenantActual.TenantId</c>, y
    /// esa conexión autentica como <c>postgres</c>, que es <b>superusuario</b>:
    /// PostgreSQL no aplica RLS a un superusuario, y ahí <c>FORCE</c> no
    /// cambia nada. Que además sea propietario de la tabla es incidental —
    /// <c>FORCE</c> existe precisamente para someter al propietario, así que
    /// no es la propiedad lo que exime, es la superusuaría. Lo que el test
    /// medía entonces era el filtro global de EF Core, es decir la primera
    /// línea de defensa, mientras su nombre prometía la segunda. Medido por
    /// mutación: retirando por completo la política <c>aislamiento_tenant</c>
    /// de la migración, el test seguía en verde. Con la lectura de abajo, no.
    /// </para>
    ///
    /// <para>
    /// El control positivo va primero y es imprescindible: un cero leído desde
    /// otro tenant solo demuestra aislamiento si la misma consulta, con el
    /// tenant correcto y el mismo rol, devuelve la fila. Sin él, un registro
    /// que nunca llegó a escribirse daría exactamente el mismo verde.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Rls_impide_leer_filas_de_otro_tenant()
    {
        var tipo = await TipoConSensibilidadAsync(SensibilidadDocumental.CategoriaEspecialSalud);
        var documento = CrearDocumentoDeEmpresa(tipo.Id);
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var servicio = CrearServicio(ActorAuditoria.Normal(Guid.NewGuid()));
        await servicio.RegistrarSiSensibleAsync(documento.Id, TipoAccesoDocumentoSensible.Apertura);

        await using var conexionRuntime = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion));
        await conexionRuntime.OpenAsync();

        var vistasDesdeSuTenant = await ContarConTenantFijadoAsync(conexionRuntime, TenantSeedData.IdPorDefecto, documento.Id);
        vistasDesdeSuTenant.Should().BeGreaterThan(0,
            "control positivo: sin esto, el cero de abajo podría deberse a que la fila nunca se escribió");

        var vistasDesdeOtroTenant = await ContarConTenantFijadoAsync(conexionRuntime, Guid.NewGuid(), documento.Id);
        vistasDesdeOtroTenant.Should().Be(0,
            "la política aislamiento_tenant filtra por el Tenant del contexto firmado (app_ctx_tenant_id()), así que otro tenant no ve el rastro " +
            "aunque conozca el DocumentoId y consulte por SQL crudo, fuera del alcance del filtro de EF");
    }

    /// <summary>
    /// Fija el Tenant en el contexto RLS firmado de la sesión —<c>app_ctx_tenant_id()</c>,
    /// de donde se alimenta la política— y cuenta las filas del rastro para un documento.
    /// Por SQL crudo a propósito: el objeto de la prueba es lo que hace la
    /// base, no lo que hace EF.
    /// </summary>
    private static async Task<long> ContarConTenantFijadoAsync(NpgsqlConnection conexion, Guid tenantId, Guid documentoId)
    {
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenantId);

        await using var comandoConteo = conexion.CreateCommand();
        comandoConteo.CommandText = """SELECT COUNT(*) FROM "RegistrosAccesoDocumentoSensible" WHERE "DocumentoId" = $1;""";
        comandoConteo.Parameters.AddWithValue(documentoId);

        return (long)(await comandoConteo.ExecuteScalarAsync())!;
    }

    /// <summary>
    /// Append-only a nivel de base, no solo de código C# (Codex, HO-099-01):
    /// conecta como <c>cae_app_runtime</c> real (login, no SET ROLE desde el
    /// propietario) y comprueba que ni siquiera un UPDATE/DELETE por SQL
    /// crudo puede tocar una fila ya escrita — la migración
    /// HabilitarRlsRegistrosAccesoDocumentoSensible revoca esos dos
    /// privilegios específicamente sobre esta tabla.
    /// </summary>
    [Fact]
    public async Task Cae_app_runtime_no_puede_actualizar_ni_borrar_filas_por_sql_directo()
    {
        var tipo = await TipoConSensibilidadAsync(SensibilidadDocumental.CategoriaEspecialSalud);
        var documento = CrearDocumentoDeEmpresa(tipo.Id);
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var servicio = CrearServicio(ActorAuditoria.Normal(Guid.NewGuid()));
        await servicio.RegistrarSiSensibleAsync(documento.Id, TipoAccesoDocumentoSensible.Apertura);

        await using var conexionRuntime = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion));
        await conexionRuntime.OpenAsync();
        await ContextoRlsDePruebas.FijarAsync(conexionRuntime, tenantId: TenantSeedData.IdPorDefecto);

        await using var comandoUpdate = conexionRuntime.CreateCommand();
        comandoUpdate.CommandText = """UPDATE "RegistrosAccesoDocumentoSensible" SET "TipoAcceso" = 'VersionAnterior';""";
        var intentoUpdate = () => comandoUpdate.ExecuteNonQueryAsync();
        (await intentoUpdate.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501");

        await using var comandoDelete = conexionRuntime.CreateCommand();
        comandoDelete.CommandText = """DELETE FROM "RegistrosAccesoDocumentoSensible";""";
        var intentoDelete = () => comandoDelete.ExecuteNonQueryAsync();
        (await intentoDelete.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501");

        // Control positivo del propio instrumento: SELECT sigue funcionando
        // con el mismo rol — si esto fallara, los dos rechazos de arriba no
        // demostrarían el REVOKE, demostrarían una conexión rota.
        await using var comandoSelect = conexionRuntime.CreateCommand();
        comandoSelect.CommandText = """SELECT COUNT(*) FROM "RegistrosAccesoDocumentoSensible" WHERE "DocumentoId" = $1;""";
        comandoSelect.Parameters.AddWithValue(documento.Id);
        var total = (long)(await comandoSelect.ExecuteScalarAsync())!;
        total.Should().BeGreaterThan(0);
    }

    /// <summary>
    /// La conexión real de una Sesión Privilegiada de plataforma (ADR-011 §
    /// 4bis) adopta <c>cae_app_soporte</c> con <c>SET ROLE</c>, sin
    /// <c>INSERT</c> sobre ninguna tabla — deliberado (ver
    /// RolSoporteSoloLectura). Su registro va por la función
    /// <c>app_registrar_acceso_documento_sensible_por_soporte</c>; si no queda
    /// escrito —aquí, porque la conexión no lleva contexto RLS firmado—, el
    /// repositorio devuelve false y el servicio falla en cerrado (DEC-36,
    /// REC-208; revisión extensa 2026-10-23, Z2-2). El camino positivo y cada
    /// precondición de la función están en
    /// <c>RegistroAccesoDocumentoSensiblePorSoporteBajoRuntimeTests</c>.
    /// </summary>
    [Fact]
    public async Task Sin_registro_en_la_conexion_de_soporte_el_servicio_falla_en_cerrado()
    {
        await using var conexionSoporte = new NpgsqlConnection(_cadenaConexion);
        await conexionSoporte.OpenAsync();
        await using (var comandoRol = conexionSoporte.CreateCommand())
        {
            comandoRol.CommandText = "SET ROLE cae_app_soporte;";
            await comandoRol.ExecuteNonQueryAsync();
        }

        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(conexionSoporte, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .Options;

        await using var dbContextSoporte = new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), _tenantActual);
        var repositorio = new RegistroAccesoDocumentoSensibleRepository(dbContextSoporte, NullLogger<RegistroAccesoDocumentoSensibleRepository>.Instance);

        // Vía SesionPrivilegiada: va por la función, que sin contexto firmado no escribe.
        var registro = new RegistroAccesoDocumentoSensible(
            Guid.NewGuid(), SensibilidadDocumental.CategoriaEspecialSalud, TipoAccesoDocumentoSensible.Apertura,
            Guid.NewGuid(), Guid.NewGuid(), TipoViaAccesoAuditoria.SesionPrivilegiada, Guid.NewGuid(), TipoActorAuditoria.Persona);

        var guardar = () => repositorio.GuardarAsync(registro);

        (await guardar.Should().NotThrowAsync()).Which.Should().BeFalse();

        // Otra vía en una conexión de soporte: el INSERT por EF choca con la ACL y tampoco escribe.
        var registroSinVia = new RegistroAccesoDocumentoSensible(
            Guid.NewGuid(), SensibilidadDocumental.CategoriaEspecialSalud, TipoAccesoDocumentoSensible.Apertura,
            Guid.NewGuid(), Guid.NewGuid(), TipoViaAccesoAuditoria.Normal, null, TipoActorAuditoria.Persona);

        (await repositorio.GuardarAsync(registroSinVia)).Should().BeFalse();

        // Y el servicio falla en cerrado: el punto de servicio no llega a entregar el contenido.
        var documentoId = Guid.NewGuid();
        var servicio = new RegistroAccesoDocumentoSensibleService(
            dbContextSoporte, dbContextSoporte,
            new ActorAuditoriaFalso(new ActorAuditoria(Guid.NewGuid(), null, TipoViaAcceso.SesionPrivilegiada, Guid.NewGuid())),
            repositorio);

        var registrar = () => servicio.RegistrarSiSensibleAsync(documentoId, TipoAccesoDocumentoSensible.Apertura);

        (await registrar.Should().ThrowAsync<AccesoDocumentoSensibleNoRegistradoException>())
            .Which.RecursoId.Should().Be(documentoId);

        // Y que la conexión de soporte siga sin INSERT: la función es la única
        // puerta. Importa porque 42501 es el mismo SQLSTATE para «permission
        // denied for table» y para «new row violates row-level security
        // policy», y el repositorio captura por código sin distinguirlos: este
        // contexto no registra TenantSelladoInterceptor ni
        // TenantRlsConnectionInterceptor, así que la fila va con TenantId vacío
        // y app.tenant_id sin fijar, y el WITH CHECK de aislamiento_tenant la
        // rechazaría igual. Sin esta comprobación, conceder INSERT a
        // cae_app_soporte —la regresión que este test vigila— dejaría el verde
        // intacto.
        //
        // Se pregunta al catálogo y no al texto del error a propósito: los
        // mensajes de PostgreSQL dependen de lc_messages y una aserción sobre
        // ellos se rompería en cualquier servidor que no hable inglés.
        await using var conexionPropietaria = new NpgsqlConnection(_cadenaConexion);
        await conexionPropietaria.OpenAsync();
        await using var comandoPrivilegios = conexionPropietaria.CreateCommand();
        comandoPrivilegios.CommandText = """
            SELECT has_table_privilege('cae_app_soporte', '"RegistrosAccesoDocumentoSensible"', 'INSERT'),
                   has_table_privilege('cae_app_soporte', '"RegistrosAccesoDocumentoSensible"', 'SELECT');
            """;

        await using var lector = await comandoPrivilegios.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();

        lector.GetBoolean(0).Should().BeFalse(
            "cae_app_soporte no tiene INSERT sobre esta tabla, y por eso el guardado falla antes de que RLS " +
            "llegue a evaluarse: la comprobación de ACL ocurre al arrancar el ejecutor");

        lector.GetBoolean(1).Should().BeTrue(
            "control positivo: la inspección de soporte SÍ lee (RolSoporteSoloLectura). Sin esto, un rol sin " +
            "ningún privilegio —o inexistente— daría exactamente el mismo verde que uno de solo lectura");

        await lector.CloseAsync();
        (await EscalarComoPropietarioAsync<long>(
            """SELECT COUNT(*) FROM "RegistrosAccesoDocumentoSensible" WHERE "DocumentoId" = ANY(@ids);""",
            [registro.DocumentoId, registroSinVia.DocumentoId, documentoId]))
            .Should().Be(0, "ninguno de los tres intentos dejó fila");
    }

    private async Task<T> EscalarComoPropietarioAsync<T>(string sql, Guid[] ids)
    {
        await using var conexion = new NpgsqlConnection(_cadenaConexion);
        await conexion.OpenAsync();
        await using var comando = conexion.CreateCommand();
        comando.CommandText = sql;
        comando.Parameters.AddWithValue("ids", ids);
        return (T)(await comando.ExecuteScalarAsync())!;
    }

    /// <summary>
    /// DEC-36 (REC-099): el registro no debe filtrarse a la auditoría
    /// general, visible por cualquier Administrador sin el permiso
    /// específico — AuditoriaInterceptor debe excluir esta entidad igual que
    /// ya excluye RegistroAuditoria (Codex, HO-099-01).
    /// </summary>
    [Fact]
    public async Task No_genera_una_fila_duplicada_en_la_auditoria_general()
    {
        var tipo = await TipoConSensibilidadAsync(SensibilidadDocumental.CategoriaEspecialSalud);
        var documento = CrearDocumentoDeEmpresa(tipo.Id);
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            // El ORDEN importa y es el mismo que en producción (ver
            // ConfiguracionDeContexto): auditoría primero, sellado después.
            // Al revés —como estaba hasta HO-099-02— las filas que añade
            // AuditoriaInterceptor nacen sin TenantId, porque sellarlas es
            // exclusivo de TenantSelladoInterceptor, y el filtro global las
            // esconde para siempre. Este test contaba entonces un cero que no
            // significaba "no se escribió" sino "no se ve", y habría seguido
            // en verde con la exclusión de AuditoriaInterceptor retirada —
            // es decir, ciego a la única mutación que existe para detectar.
            .AddInterceptors(
                new CaeManager.Infrastructure.Auditing.AuditoriaInterceptor(new ActorAuditoriaFalso(ActorAuditoria.Normal(Guid.NewGuid()))),
                new TenantSelladoInterceptor(_tenantActual))
            .Options;

        await using var dbContextConAuditoria = new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), _tenantActual);
        var repositorio = new RegistroAccesoDocumentoSensibleRepository(dbContextConAuditoria, NullLogger<RegistroAccesoDocumentoSensibleRepository>.Instance);

        var registro = new RegistroAccesoDocumentoSensible(
            documento.Id, SensibilidadDocumental.CategoriaEspecialSalud, TipoAccesoDocumentoSensible.Apertura,
            Guid.NewGuid(), Guid.NewGuid(), TipoViaAccesoAuditoria.Normal, null, TipoActorAuditoria.Persona);

        (await repositorio.GuardarAsync(registro)).Should().BeTrue();

        // Control positivo del instrumento, y no es opcional: una entidad que
        // SÍ se audita, guardada por el mismo contexto y contada por la misma
        // consulta. Sin él, el cero de abajo sale igual de "excluida
        // correctamente" que de "escrita sin TenantId y escondida", y esas dos
        // cosas no se parecen en nada.
        dbContextConAuditoria.Empresas.Add(new Empresa("Auditada S.L."));
        await dbContextConAuditoria.SaveChangesAsync();

        var filasDeUnaEntidadAuditada = await _dbContext.RegistrosAuditoria
            .CountAsync(r => r.EntidadTipo == nameof(Empresa));

        filasDeUnaEntidadAuditada.Should().BeGreaterThan(0,
            "si ni siquiera una entidad auditada normal se ve por esta consulta, el cero de la aserción " +
            "siguiente no demuestra que el rastro esté excluido: demuestra que no estamos mirando");

        var filasEnAuditoriaGeneral = await _dbContext.RegistrosAuditoria
            .CountAsync(r => r.EntidadTipo == nameof(RegistroAccesoDocumentoSensible));

        filasEnAuditoriaGeneral.Should().Be(0,
            "el rastro de acceso sensible no puede filtrarse a la auditoría general, que ve cualquier " +
            "Administrador sin el permiso específico que DEC-36 exige para consultarlo");
    }
}

/// <summary>Actor fijo, para no depender de una sesión real en estas pruebas.</summary>
internal class ActorAuditoriaFalso(ActorAuditoria actor) : IActorAuditoria
{
    public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
    public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
}
