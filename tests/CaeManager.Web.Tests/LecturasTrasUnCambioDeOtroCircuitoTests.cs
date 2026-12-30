using System.Reflection;
using CaeManager.Application.Alertas;
using CaeManager.Application.Asignaciones.Queries.ObtenerAsignacionesDocumentacionPorCentro;
using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Queries.ObtenerDocumentacionEmpresasDeCentro;
using CaeManager.Application.Centros.Queries.ObtenerDocumentacionRequeridaDeCentro;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Application.Documentos.Queries.ObtenerFichaDocumento360;
using CaeManager.Application.Documentos.SituacionEnCentro;
using CaeManager.Application.Subcontratas;
using CaeManager.Application.Subcontratas.Queries.ObtenerTrabajadoresDocumentacionPorSubcontrata;
using CaeManager.Application.TiposDocumento.Queries.ObtenerEstadoTipoDocumento;
using CaeManager.Application.Trabajadores.Queries.ObtenerDocumentacionPorCentroDeTrabajador;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El contexto de datos vive lo que el circuito. Cada caso lee, cambia el dato desde otro contexto y vuelve a leer con el
/// primero: con las filas rastreadas como entidades, la segunda lectura devolvía los valores de la primera. Un caso por
/// cada lectura corregida. Vive aquí porque necesita el <see cref="CaeManagerDbContext"/> real.
/// </summary>
public partial class LecturasTrasUnCambioDeOtroCircuitoTests : IAsyncLifetime
{
    private static readonly string[] Tablas =
    [
        "TiposDocumento", "TiposDocumentoAlias", "TiposDocumentoCentros", "ToleranciasDocumentoClienteEmpresarial", "Documentos",
        "AcreditacionesDocumentoPlataforma", "RechazosAcreditacionDocumentoPlataforma", "CanalesGestionDocumental", "Centros", "Empresas", "Trabajadores", "Asignaciones",
        "ParametrosSistema", "ProveedoresPlataformaCae", "Proyectos", "ProyectosTecnicos", "ProyectosRequisitos",
        "DelegacionesEmpresa", "RelacionesEmpresariales", "VerificacionesExternaSubcontrata", "Vehiculos",
        "AspNetUsers", "AsignacionesOperadorDelegado", "DelegacionesTenant", "AsignacionesOperacion", "Tenants",
        "FirmasEnCampoDocumento"
    ];

    // Sin claves ajenas: solo se crean las tablas que leen estos cálculos.
    private readonly SqliteConnection _conexion = new("Data Source=:memory:;Foreign Keys=False");
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Empresa _empresa = new("Empleadora Uno", "B12345674");
    private readonly Empresa _cliente = new("Cliente Uno", "B87654323");
    private readonly Centro _centro;
    private readonly Trabajador _trabajador;

    public LecturasTrasUnCambioDeOtroCircuitoTests()
    {
        _centro = new Centro(_cliente.Id, _empresa.Id, "Centro Uno");
        _trabajador = Trabajador.DeEmpresa(_empresa.Id, "Ana", "Prueba", "12345678Z");
    }

    private static DateOnly Hoy => DiaDeNegocio.Hoy();

    public async Task InitializeAsync()
    {
        await _conexion.OpenAsync();
        // La usa una restricción de Documentos; es de PostgreSQL.
        _conexion.CreateFunction("num_nonnulls", (object?[] valores) => valores.Count(v => v is not null and not DBNull), isDeterministic: true);
        await using var contexto = CrearContexto();
        var guion = contexto.Database.GenerateCreateScript();
        foreach (var tabla in Tablas)
        {
            var inicio = guion.IndexOf($"CREATE TABLE \"{tabla}\"", StringComparison.Ordinal);
            inicio.Should().BeGreaterThanOrEqualTo(0, $"el guion generado debe incluir la tabla {tabla}");
            await using var orden = _conexion.CreateCommand();
            orden.CommandText = guion[inicio..(guion.IndexOf("\n);", inicio, StringComparison.Ordinal) + 3)];
            await orden.ExecuteNonQueryAsync();
        }

        contexto.AddRange(_empresa, _cliente, _centro, _trabajador, new Asignacion(_trabajador.Id, _centro.Id, Hoy.AddMonths(-2)), new ParametroSistema(30, 15));
        await contexto.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _conexion.DisposeAsync();

    [Fact]
    public async Task Estado_del_Centro_un_Tipo_que_pasa_a_exigirse_sale_como_falta()
    {
        var tipo = await SembrarTipoAsync(incluido: false);
        await using var circuito = CrearContexto();
        (await CausasAsync(circuito)).Should().BeEmpty("control: excluido, no se exige");

        await CambiarFilaAsync(tipo, incluido: true);

        (await CausasAsync(circuito)).Should().ContainSingle().Which.Estado.Should().Be(EstadoDocumento.Faltante);
    }

    [Fact]
    public async Task Estado_del_Centro_un_rechazo_de_la_plataforma_cuenta_cuando_el_Tipo_pasa_a_exigirse()
    {
        var tipo = await SembrarTipoAsync(incluido: false);
        await SembrarAcreditacionAsync(tipo, rechazada: true);
        await using var circuito = CrearContexto();
        (await CausasAsync(circuito)).Should().BeEmpty("control: excluido, su rechazo no cuenta");

        await CambiarFilaAsync(tipo, incluido: true);

        (await CausasAsync(circuito)).Should().ContainSingle(c => c.Bloqueante);
    }

    [Fact]
    public async Task Estado_del_Centro_un_rechazo_se_evalua_con_el_tipo_de_contratacion_actual_del_Trabajador()
    {
        var tipo = await SembrarTipoAsync(incluido: null, soloPara: TipoContratacion.Autonomo);
        await SembrarAcreditacionAsync(tipo, rechazada: true);
        await using var circuito = CrearContexto();
        (await CausasAsync(circuito)).Should().BeEmpty("control: por cuenta ajena no se le exige");

        await using (var otro = CrearContexto())
        {
            (await otro.Trabajadores.SingleAsync()).CambiarTipoContratacion(TipoContratacion.Autonomo);
            await otro.SaveChangesAsync();
        }

        (await CausasAsync(circuito)).Should().ContainSingle(c => c.Bloqueante);
    }

    [Fact]
    public async Task Pendiente_en_plataforma_cuenta_cuando_el_Tipo_pasa_a_exigirse()
    {
        var tipo = await SembrarTipoAsync(incluido: false);
        await SembrarAcreditacionAsync(tipo, rechazada: false);
        await using var circuito = CrearContexto();
        (await CausasAsync(circuito)).Should().BeEmpty("control: excluido, no está pendiente");

        await CambiarFilaAsync(tipo, incluido: true);

        (await CausasAsync(circuito)).Should().ContainSingle(c => c.PendienteEnPlataforma);
    }

    [Fact]
    public async Task Cumplimiento_de_Trabajadores_incluye_el_par_que_pasa_a_exigirse()
    {
        var tipo = await SembrarTipoAsync(incluido: false);
        await using var circuito = CrearContexto();
        (await Calculo(circuito).ObtenerParesExigidosAsync([_centro.Id], default)).Should().BeEmpty();

        await CambiarFilaAsync(tipo, incluido: true);

        (await Calculo(circuito).ObtenerParesExigidosAsync([_centro.Id], default)).Should().ContainSingle();
    }

    [Fact]
    public async Task Cumplimiento_de_Empresas_incluye_el_par_que_pasa_a_exigirse()
    {
        var tipo = await SembrarTipoAsync(incluido: false, ambito: AmbitoAplicacion.Empresa);
        await using var circuito = CrearContexto();
        (await Calculo(circuito).ObtenerParesDeEmpresaExigidosAsync([_centro.Id], default)).Should().BeEmpty();

        await CambiarFilaAsync(tipo, incluido: true);

        (await Calculo(circuito).ObtenerParesDeEmpresaExigidosAsync([_centro.Id], default)).Should().ContainSingle();
    }

    [Fact]
    public async Task Requisitos_del_Centro_ensenan_la_fila_actual()
    {
        var tipo = await SembrarTipoAsync(incluido: false);
        await using var circuito = CrearContexto();
        (await RequisitosAsync(circuito)).Should().ContainSingle().Which.Aplica.Should().BeFalse();

        await CambiarFilaAsync(tipo, incluido: true);

        (await RequisitosAsync(circuito)).Should().ContainSingle().Which.Aplica.Should().BeTrue();
    }

    [Fact]
    public async Task Documentacion_de_los_Trabajadores_del_Centro_sigue_la_exigencia_actual()
    {
        var tipo = await SembrarTipoAsync(incluido: false);
        await using var circuito = CrearContexto();
        (await LeerAsync(circuito)).Documentos.Should().BeEmpty();

        await CambiarFilaAsync(tipo, incluido: true);

        (await LeerAsync(circuito)).Documentos.Should().ContainSingle();

        async Task<TrabajadorAsignacionDocumentacionDto> LeerAsync(CaeManagerDbContext db) =>
            (await new ObtenerAsignacionesDocumentacionPorCentroQueryHandler(db, db, db, db, db, db, Alcance, Situacion)
                .Handle(new(_centro.Id), default)).Single();
    }

    [Fact]
    public async Task Ficha_del_Tipo_de_Documento_ensena_si_el_Centro_bloquea_ahora()
    {
        var tipo = await SembrarTipoAsync(incluido: true);
        await using var circuito = CrearContexto();
        (await LeerAsync(circuito)).BloqueaAcceso.Should().BeFalse();

        await CambiarFilaAsync(tipo, incluido: true, bloqueaAcceso: true);

        (await LeerAsync(circuito)).BloqueaAcceso.Should().BeTrue();

        async Task<CentroExigenciaTipoDocumentoDto> LeerAsync(CaeManagerDbContext db) =>
            (await new ObtenerEstadoTipoDocumentoQueryHandler(
                    db, db, db, db, db, Calculo(db), Alcance, Doble.De<ICurrentUserService>("Administrador"), Doble.De<IPoliticaNotaInterna>())
                .Handle(new(tipo), default))!.CentrosExigencia!.Single();
    }

    [Fact]
    public async Task Documentos_de_las_Empresas_del_Centro_ensenan_la_vigencia_corregida()
    {
        var tipo = await SembrarTipoAsync(incluido: true, ambito: AmbitoAplicacion.Empresa);
        await SembrarDocumentoAsync(Documento.DeEmpresa(_empresa.Id, tipo, Hoy.AddMonths(-1), VigenciaDocumento.VenceEl(Hoy.AddYears(1))));
        await using var circuito = CrearContexto();
        (await LeerAsync(circuito)).Should().Be(Hoy.AddYears(1));

        await CorregirVigenciaAsync(Hoy.AddMonths(6));

        (await LeerAsync(circuito)).Should().Be(Hoy.AddMonths(6));

        async Task<DateOnly?> LeerAsync(CaeManagerDbContext db) =>
            (await DocumentosDeEmpresasAsync(db)).Single().Documentos.Single().FechaVencimiento;
    }

    [Fact]
    public async Task Ficha_del_Documento_ensena_la_vigencia_corregida_de_sus_versiones()
    {
        var tipo = await SembrarTipoAsync(incluido: false);
        var documento = await SembrarDocumentoAsync(
            Documento.DeTrabajador(_trabajador.Id, tipo, Hoy.AddMonths(-1), VigenciaDocumento.VenceEl(Hoy.AddYears(1))));
        await using var circuito = CrearContexto();
        (await LeerAsync(circuito)).Should().Be(Hoy.AddYears(1));

        await CorregirVigenciaAsync(Hoy.AddMonths(6));

        (await LeerAsync(circuito)).Should().Be(Hoy.AddMonths(6));

        async Task<DateOnly?> LeerAsync(CaeManagerDbContext db) =>
            (await FichaAsync(db, documento, AmbitoAplicacion.Trabajador)).Versiones.Single().FechaVencimiento;
    }

    [Fact]
    public async Task Ficha_del_Documento_ensena_si_el_Centro_que_lo_exige_bloquea_ahora()
    {
        var tipo = await SembrarTipoAsync(incluido: true);
        var documento = await SembrarDocumentoAsync(
            Documento.DeTrabajador(_trabajador.Id, tipo, Hoy.AddMonths(-1), VigenciaDocumento.VenceEl(Hoy.AddYears(1))));
        await using var circuito = CrearContexto();
        (await FichaAsync(circuito, documento, AmbitoAplicacion.Trabajador)).DondeSeExige.Should().ContainSingle()
            .Which.BloqueaAcceso.Should().BeFalse();

        await CambiarFilaAsync(tipo, incluido: true, bloqueaAcceso: true);

        (await FichaAsync(circuito, documento, AmbitoAplicacion.Trabajador)).DondeSeExige.Should().ContainSingle()
            .Which.BloqueaAcceso.Should().BeTrue();
    }

    [Fact]
    public async Task Ficha_del_Documento_de_una_Empresa_incluye_el_Centro_que_pasa_a_exigirlo()
    {
        var tipo = await SembrarTipoAsync(incluido: false, ambito: AmbitoAplicacion.Empresa);
        var documento = await SembrarDocumentoAsync(
            Documento.DeEmpresa(_empresa.Id, tipo, Hoy.AddMonths(-1), VigenciaDocumento.VenceEl(Hoy.AddYears(1))));
        await using var circuito = CrearContexto();
        (await FichaAsync(circuito, documento, AmbitoAplicacion.Empresa)).DondeSeExige.Should().BeEmpty();

        await CambiarFilaAsync(tipo, incluido: true);

        (await FichaAsync(circuito, documento, AmbitoAplicacion.Empresa)).DondeSeExige.Should().ContainSingle();
    }

    [Fact]
    public async Task Documentos_de_las_Empresas_del_Centro_aparecen_cuando_pasa_a_tener_gestion_CAE()
    {
        await SembrarTipoAsync(incluido: true, ambito: AmbitoAplicacion.Empresa);
        await CambiarGestionCaeAsync(ModalidadGestionCae.SinGestionCae);
        await using var circuito = CrearContexto();
        (await DocumentosDeEmpresasAsync(circuito)).Should().BeEmpty();

        await CambiarGestionCaeAsync(ModalidadGestionCae.ConGestionCae);

        (await DocumentosDeEmpresasAsync(circuito)).Should().ContainSingle();

        async Task CambiarGestionCaeAsync(ModalidadGestionCae modalidad)
        {
            await using var otro = CrearContexto();
            (await otro.Centros.SingleAsync()).EstablecerGestionCae(modalidad);
            await otro.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task Requisitos_del_Centro_heredan_la_tolerancia_actual_del_Cliente_empresarial()
    {
        var tipo = await SembrarTipoAsync(incluido: true);
        await using (var siembra = CrearContexto())
        {
            siembra.Add(new ToleranciaDocumentoClienteEmpresarial(_centro.ClienteId, tipo, 5));
            await siembra.SaveChangesAsync();
        }
        await using var circuito = CrearContexto();
        (await RequisitosAsync(circuito)).Single().ToleranciaHeredadaDias.Should().Be(5);

        await using (var otro = CrearContexto())
        {
            var fila = await otro.Set<ToleranciaDocumentoClienteEmpresarial>().SingleAsync();
            otro.Entry(fila).Property(t => t.ToleranciaDias).CurrentValue = 9;
            await otro.SaveChangesAsync();
        }

        (await RequisitosAsync(circuito)).Single().ToleranciaHeredadaDias.Should().Be(9);
    }
    [Fact]
    public async Task Documentos_que_faltan_siguen_la_exigencia_actual()
    {
        var tipo = await SembrarTipoAsync(incluido: false);
        await using var circuito = CrearContexto();
        (await LeerAsync(circuito)).Should().BeEmpty();

        await CambiarFilaAsync(tipo, incluido: true);

        (await LeerAsync(circuito)).Should().ContainSingle();

        Task<IReadOnlyList<DocumentoFaltanteDto>> LeerAsync(CaeManagerDbContext db) =>
            new DocumentosFaltantesService(db, db, db).CalcularAsync(
                [new(_trabajador.Id, "Ana", _centro.Id, "Centro Uno", TipoContratacion.CuentaAjena)], default);
    }

    [Fact]
    public async Task Detalle_y_cumplimiento_de_una_Subcontrata_siguen_la_exigencia_actual()
    {
        var tipo = await SembrarTipoAsync(incluido: false);
        var subcontrata = Guid.NewGuid();
        await using (var siembra = CrearContexto())
        {
            var suyo = Trabajador.DeSubcontrata(subcontrata, "Luis", "Prueba", "87654321X");
            siembra.AddRange(suyo, new Asignacion(suyo.Id, _centro.Id, Hoy.AddMonths(-2)));
            await siembra.SaveChangesAsync();
        }
        await using var circuito = CrearContexto();
        (await RequeridosAsync(circuito)).Should().Be(0);

        await CambiarFilaAsync(tipo, incluido: true);

        (await RequeridosAsync(circuito)).Should().Be(1);

        async Task<int> RequeridosAsync(CaeManagerDbContext db)
        {
            var agregado = (await new CalculoEstadoSubcontrataService(db, db, db, db, db, db, Alcance, db, db)
                .CalcularCumplimientoAsync([subcontrata], default)).Values.Sum(f => f.Requeridos);
            var detalle = (await new ObtenerTrabajadoresDocumentacionPorSubcontrataQueryHandler(db, db, db, db, db, db, Alcance, db, db)
                .Handle(new(subcontrata), default)).Single();
            detalle.Cumplimiento.Requeridos.Should().Be(agregado);
            detalle.Documentos.Should().HaveCount(agregado);
            return agregado;
        }
    }
    [Fact]
    public async Task Documentacion_por_Centro_de_un_Trabajador_sigue_la_exigencia_actual()
    {
        var tipo = await SembrarTipoAsync(incluido: false);
        await using var circuito = CrearContexto();
        var antes = await LeerAsync(circuito);
        antes.Documentos.Should().BeEmpty();
        antes.Cumplimiento.Requeridos.Should().Be(0);

        await CambiarFilaAsync(tipo, incluido: true, bloqueaAcceso: true);

        var despues = await LeerAsync(circuito);
        despues.Documentos.Should().ContainSingle().Which.Estado.Should().Be(EstadoDocumento.Faltante);
        despues.Cumplimiento.Should().Be(new FraccionCumplimiento(0, 1));
        despues.CumplimientoEnElCentro.Should().Be(new FraccionCumplimiento(0, 1));

        async Task<CentroDocumentacionTrabajadorDto> LeerAsync(CaeManagerDbContext db) =>
            (await new ObtenerDocumentacionPorCentroDeTrabajadorQueryHandler(db, db, db, db, db, db, db, Alcance, Situacion)
                .Handle(new(_trabajador.Id), default)).Single();
    }

    [Fact]
    public async Task Un_rechazo_y_un_par_exigido_llevan_el_nombre_y_el_Cliente_empresarial_actuales()
    {
        var tipo = await SembrarTipoAsync(incluido: true);
        await SembrarAcreditacionAsync(tipo, rechazada: true);
        await using var circuito = CrearContexto();
        (await CausasAsync(circuito)).Should().ContainSingle(c => c.Bloqueante).Which.Descripcion.Should().Contain("Ana");
        (await Calculo(circuito).ObtenerParesExigidosAsync([_centro.Id], default)).Single()
            .ClienteEmpresarialId.Should().Be(_centro.ClienteId);

        var otroCliente = Guid.NewGuid();
        await using (var otro = CrearContexto())
        {
            otro.Entry(await otro.Trabajadores.SingleAsync()).Property(t => t.Nombre).CurrentValue = "Berta";
            // Es parte de una clave y EF no deja cambiarla en la entidad: se escribe en la fila.
            await otro.Centros.ExecuteUpdateAsync(c => c.SetProperty(x => x.ClienteId, otroCliente));
            await otro.SaveChangesAsync();
        }

        (await CausasAsync(circuito)).Should().ContainSingle(c => c.Bloqueante).Which.Descripcion.Should().Contain("Berta");
        (await Calculo(circuito).ObtenerParesExigidosAsync([_centro.Id], default)).Single()
            .ClienteEmpresarialId.Should().Be(otroCliente);
    }

    [Fact]
    public async Task Lo_que_pide_un_evento_lleva_el_nombre_actual_del_Tipo()
    {
        var tipo = await SembrarTipoAsync(incluido: null);
        await using (var siembra = CrearContexto())
        {
            var evento = Proyecto.Crear(_centro.ClienteId, _centro.Id, "Evento", Hoy.AddDays(-1), Hoy.AddDays(30), null, TipoProyecto.Evento);
            siembra.AddRange(evento, new ProyectoTecnico(evento.Id, _trabajador.Id, Hoy.AddDays(-1)), new ProyectoRequisito(evento.Id, tipo));
            // Sin la Asignación, la única vía que lo exige es el evento.
            siembra.Remove(await siembra.Asignaciones.SingleAsync());
            await siembra.SaveChangesAsync();
        }
        await using var circuito = CrearContexto();
        (await CausasAsync(circuito)).Should().ContainSingle().Which.Descripcion.Should().StartWith("Formación");

        await using (var otro = CrearContexto())
        {
            otro.Entry(await otro.TiposDocumento.SingleAsync()).Property(t => t.Nombre).CurrentValue = "Aptitud";
            await otro.SaveChangesAsync();
        }

        (await CausasAsync(circuito)).Should().ContainSingle().Which.Descripcion.Should().StartWith("Aptitud");
    }

    [Fact]
    public async Task Pendiente_en_plataforma_bloquea_el_acceso_cuando_el_Centro_pasa_a_marcarlo()
    {
        var tipo = await SembrarTipoAsync(incluido: true);
        await SembrarAcreditacionAsync(tipo, rechazada: false);
        await using var circuito = CrearContexto();
        (await CausasAsync(circuito)).Should().ContainSingle(c => c.PendienteEnPlataforma).Which.BloqueaAcceso.Should().BeFalse();

        await CambiarFilaAsync(tipo, incluido: true, bloqueaAcceso: true);

        (await CausasAsync(circuito)).Should().ContainSingle(c => c.PendienteEnPlataforma).Which.BloqueaAcceso.Should().BeTrue();
    }

    [Fact]
    public async Task Directorio_de_usuarios_ensena_una_cuenta_que_otra_persona_desactivo()
    {
        await using (var siembra = CrearContexto())
        {
            siembra.Users.Add(new ApplicationUser
            {
                Id = Guid.NewGuid(),
                TenantId = _tenant,
                UserName = "ana@ejemplo.test",
                Email = "ana@ejemplo.test",
                NombreCompleto = "Ana Prueba"
            });
            await siembra.SaveChangesAsync();
        }
        await using var circuito = CrearContexto();
        (await DesactivadaAsync(circuito)).Should().BeFalse();

        await using (var otro = CrearContexto())
        {
            (await otro.Users.SingleAsync()).Desactivar();
            await otro.SaveChangesAsync();
        }

        (await DesactivadaAsync(circuito)).Should().BeTrue();

        async Task<bool> DesactivadaAsync(CaeManagerDbContext db)
        {
            var tenant = new TenantActualAmbiental { TenantId = _tenant };
            using var usuarios = new UserManager<ApplicationUser>(
                new AlmacenUsuarios(db, tenant), null!, null!, null!, null!, null!, null!, null!, null!);
            var directorio = new DirectorioUsuariosTenant(usuarios, db, tenant, new PuertaAccesoDatos(), db, null!);
            return (await directorio.ObtenerVisiblesAsync()).Single().EstaDesactivada(DateTimeOffset.UtcNow);
        }
    }

    // Sin límites (null) salvo lo hecho para otro Cliente empresarial, que nunca es null: aquí, nada.
    private static IAlcanceDatosService Alcance => Doble.De<IAlcanceDatosService>(new HashSet<Guid>());
    private static ISituacionDocumentosEnCentrosService Situacion =>
        Doble.De<ISituacionDocumentosEnCentrosService>(SituacionDocumentosEnCentros.Vacia);

    private static CalculoEstadoCentroService Calculo(CaeManagerDbContext db) => new(db, db, db, db, db, db, db, db, db);

    private async Task<IReadOnlyList<CausaEstadoCentro>> CausasAsync(CaeManagerDbContext db) =>
        (await Calculo(db).CalcularAsync([_centro.Id], default))[_centro.Id].Causas;

    private async Task<IReadOnlyList<DocumentacionRequeridaCentroDto>> RequisitosAsync(CaeManagerDbContext db) =>
        (await new ObtenerDocumentacionRequeridaDeCentroQueryHandler(db, db, Alcance).Handle(new(_centro.Id), default))!;

    private async Task<FichaDocumento360Dto> FichaAsync(CaeManagerDbContext db, Guid documento, AmbitoAplicacion ambito)
    {
        // La cabecera no se prueba aquí: solo abre la puerta y dice el ámbito.
        var cabecera = (DocumentoDetalleDto)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(DocumentoDetalleDto));
        return (await new ObtenerFichaDocumento360QueryHandler(
                Doble.De<IMediator>(cabecera with { PropietarioNombre = "Ana", TipoDocumentoNombre = "Formación", Ambito = ambito }),
                db, db, db, db, db, db, db, db, Calculo(db), Alcance)
            .Handle(new(documento), default))!;
    }

    private async Task<IReadOnlyList<DocumentacionEmpresaCentroDto>> DocumentosDeEmpresasAsync(CaeManagerDbContext db) =>
        await new ObtenerDocumentacionEmpresasDeCentroQueryHandler(
                db, db, db, db, db, db, Alcance, Doble.De<IMediator>(await RequisitosAsync(db)), Situacion)
            .Handle(new(_centro.Id), default);

    /// <param name="incluido"><c>null</c>: sin fila del Centro, manda la serie del tipo.</param>
    private async Task<Guid> SembrarTipoAsync(
        bool? incluido, AmbitoAplicacion ambito = AmbitoAplicacion.Trabajador, TipoContratacion? soloPara = null)
    {
        await using var contexto = CrearContexto();
        var tipo = new TipoDocumento("Formación", null, aplicaVencimientoAutomatico: false, 1, ambito, RequisitoDocumental.Si);
        contexto.TiposDocumento.Add(tipo);
        if (soloPara is { } contratacion)
            contexto.Entry(tipo).Property(t => t.TiposContratacionDeSerie).CurrentValue = Enum.Parse<TiposContratacion>(contratacion.ToString());
        if (incluido is { } valor)
            contexto.TiposDocumentoCentros.Add(new TipoDocumentoCentro(tipo.Id, _centro.Id, valor));
        await contexto.SaveChangesAsync();
        return tipo.Id;
    }

    private async Task SembrarAcreditacionAsync(Guid tipo, bool rechazada)
    {
        var documento = await SembrarDocumentoAsync(
            Documento.DeTrabajador(_trabajador.Id, tipo, Hoy.AddMonths(-1), VigenciaDocumento.VenceEl(Hoy.AddYears(1))));
        await using var contexto = CrearContexto();
        var canal = CanalGestionDocumental.DePlataforma(_centro.Id, "Principal", Guid.NewGuid(), null, null, null);
        var acreditacion = new AcreditacionDocumentoPlataforma(documento, canal.Id);
        if (rechazada)
        {
            acreditacion.MarcarSubida();
            acreditacion.Rechazar(Enum.GetValues<CausaRechazoAcreditacion>()[0], "Falta la firma", DateTime.UtcNow);
        }
        contexto.AddRange(canal, acreditacion);
        await contexto.SaveChangesAsync();
    }

    private async Task<Guid> SembrarDocumentoAsync(Documento documento)
    {
        await using var contexto = CrearContexto();
        contexto.Documentos.Add(documento);
        await contexto.SaveChangesAsync();
        return documento.Id;
    }

    private async Task CambiarFilaAsync(Guid tipoId, bool incluido, bool bloqueaAcceso = false, int? toleranciaDias = null)
    {
        await using var otro = CrearContexto();
        (await otro.TiposDocumentoCentros.SingleAsync(tc => tc.TipoDocumentoId == tipoId))
            .Actualizar(incluido, null, bloqueaAcceso, archivoUrl: null, nombreArchivoOriginal: null, toleranciaDias);
        await otro.SaveChangesAsync();
    }

    private async Task CorregirVigenciaAsync(DateOnly vence)
    {
        await using var otro = CrearContexto();
        var documento = await otro.Documentos.SingleAsync();
        documento.CorregirVigencia(documento.FechaEmision, VigenciaDocumento.VenceEl(vence));
        await otro.SaveChangesAsync();
    }

    private CaeManagerDbContext CrearContexto()
    {
        var tenant = new TenantActualAmbiental { TenantId = _tenant };
        return new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>().UseSqlite(_conexion).AddInterceptors(new TenantSelladoInterceptor(tenant)).Options,
            new EphemeralDataProtectionProvider(), tenant);
    }

    /// <summary>Devuelve la primera respuesta fijada cuyo tipo encaja; si no, sí a un booleano y <c>null</c> (sin recorte) al resto.</summary>
    public class Doble : DispatchProxy
    {
        private object?[] _respuestas = [];

        public static T De<T>(params object?[] respuestas) where T : class
        {
            var doble = Create<T, Doble>();
            ((Doble)(object)doble)._respuestas = respuestas;
            return doble;
        }

        protected override object? Invoke(MethodInfo? metodo, object?[]? argumentos)
        {
            if (!metodo!.ReturnType.IsGenericType || metodo.ReturnType.GetGenericTypeDefinition() != typeof(Task<>))
                throw new NotSupportedException($"El doble no responde a {metodo.Name}.");
            var tipo = metodo.ReturnType.GetGenericArguments()[0];
            var valor = _respuestas.FirstOrDefault(tipo.IsInstanceOfType) ?? (tipo == typeof(bool) ? true : null);
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(tipo).Invoke(null, [valor]);
        }
    }
}
