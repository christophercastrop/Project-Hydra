using System.Data.Common;
using System.Diagnostics;
using System.Reflection;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.PendientesValidacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class LecturaInboundBajoRuntimeTests(ITestOutputHelper salida)
{
    [Fact]
    public async Task Solo_el_lector_guardado_tiene_acceso_a_las_expresiones_de_las_funciones_tabulares()
    {
        await using var db = Contexto(_lector.Id, _usuarioLector);
        var mapeo = typeof(FuncionesLecturaDocumentalInbound);
        mapeo.Assembly.GetTypes().Where(t => t.IsSubclassOf(mapeo)).Should().Equal(typeof(LectorDocumentosInboundEnBase));
        typeof(LectorDocumentosInboundEnBase).IsSealed.Should().BeTrue();
        var metodos = mapeo.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static
            | BindingFlags.Public | BindingFlags.NonPublic);
        metodos.Where(m => m.Name != "MapearLecturaDocumentalInbound").Should()
            .OnlyContain(m => m.IsPrivate || (m.IsFamily && !m.IsStatic));
        foreach (var nombre in new[] { "app_inbound_autorizacion_del_contrato", "app_inbound_documentos_autorizados_v2" })
        {
            var funcion = db.Model.GetDbFunctions().Single(f => f.Schema == "public" && f.Name == nombre);
            var marcador = funcion.MethodInfo!;
            marcador.DeclaringType.Should().Be(mapeo);
            marcador.IsPrivate.Should().BeTrue();
            marcador.IsStatic.Should().BeTrue();
            marcador.GetParameters().Select(p => p.ParameterType).Should().Equal(typeof(Guid));
            var fila = db.Model.FindEntityType(funcion.ReturnType.GetGenericArguments().Single())!;
            fila.ClrType.IsNestedPrivate.Should().BeTrue();
            fila.FindPrimaryKey().Should().BeNull();
            fila.GetTableName().Should().BeNull();
        }
    }

    [Fact]
    public async Task La_cola_conserva_los_pares_con_otra_Participacion_sin_vinculo_y_no_anticipa_el_reingreso()
    {
        Guid[] ids = [_vigente.Id, _sinAutorizacion.Id, _sinVinculo.Id];
        var cartera = new AlcanceDatosServiceFalso(clienteIds: [_vigente.ClienteEmpresarialId]);
        var antes = await ColaDeLaMuestraAsync(ids, cartera);
        // La autorización M1 ya no decide. El consentimiento permite el mismo original de Empresa en dos contratos.
        antes.Select(d => (d.ContratoAccesoId, d.DocumentoOrigenId)).Should().BeEquivalentTo(
            [(_vigente.Id, _deEmpresa), (_vigente.Id, _deTrabajador), (_sinAutorizacion.Id, _deEmpresa)]);

        await using var db = Contexto(_lector.Id, _usuarioLector);
        var otra = Empresa.CrearComoContraparte("Otra Empresa contratista", "B10380202");
        db.Empresas.Add(otra);
        await db.SaveChangesAsync();
        var contrato = await db.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _vigente.Id);
        contrato.AnadirParticipacion(otra.Id, _hoy);
        await db.SaveChangesAsync();

        var despues = await ColaDeLaMuestraAsync(ids, cartera);

        despues.Select(d => (d.ContratoAccesoId, d.DocumentoOrigenId)).Should().BeEquivalentTo(
            antes.Select(d => (d.ContratoAccesoId, d.DocumentoOrigenId)));
        despues.Should().OnlyContain(d => d.EmpresaContratista == "Empresa contratista" && d.CifEmpresaContratista == "B10380194");

        contrato.RetirarParticipacion(contrato.EmpresaContratistaId, _hoy, _usuarioLector, DateTime.UtcNow);
        await db.SaveChangesAsync();
        contrato.AnadirParticipacion(contrato.EmpresaContratistaId, _hoy.AddDays(1), TratamientoRequisitosReingreso.Conservar, _usuarioLector, DateTime.UtcNow);
        await db.SaveChangesAsync();
        var participaciones = await db.ParticipacionesContratoAcceso.AsNoTracking()
            .Where(p => p.ContratoAccesoId == contrato.Id).ToListAsync();
        participaciones.Single(p => p.EmpresaContratistaId == otra.Id).TenantContratistaId.Should().BeNull();
        participaciones.Single(p => p.FechaAlta == _hoy.AddDays(1)).TenantContratistaId.Should().Be(_contratista.Id);

        var trasRetirada = await ColaDeLaMuestraAsync(ids, cartera);
        trasRetirada.Select(d => (d.ContratoAccesoId, d.DocumentoOrigenId)).Should().BeEquivalentTo(
            [(_sinAutorizacion.Id, _deEmpresa)], "hoy solo queda vigente en el primer contrato la Participación sin vínculo");
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        (await tec.AccesosLecturaInbound.Select(a => a.ContratoAccesoId).ToListAsync()).Should().BeEquivalentTo(
            [_vigente.Id, _sinAutorizacion.Id, _vigente.Id, _sinAutorizacion.Id, _sinAutorizacion.Id]);
    }

    [Theory]
    [InlineData(TratamientoRequisitosReingreso.Conservar)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar)]
    public async Task El_reingreso_solo_filtra_la_cola_de_su_contrato(TratamientoRequisitosReingreso tratamiento)
    {
        Guid[] ids = [_vigente.Id, _sinAutorizacion.Id];
        var cartera = new AlcanceDatosServiceFalso(clienteIds: [_vigente.ClienteEmpresarialId]);
        var antes = await ColaDeLaMuestraAsync(ids, cartera);
        antes.Should().HaveCount(3);
        await using var db = Contexto(_lector.Id, _usuarioLector);
        var otra = Empresa.CrearComoContraparte("Otra Empresa contratista", "B10380202");
        db.Empresas.Add(otra);
        await db.SaveChangesAsync();
        var contrato = await db.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _vigente.Id);
        contrato.AnadirParticipacion(otra.Id, _hoy.AddDays(-2));
        await db.SaveChangesAsync();
        contrato.RetirarParticipacion(contrato.EmpresaContratistaId, _hoy.AddDays(-1), _usuarioLector, DateTime.UtcNow);
        await db.SaveChangesAsync();
        contrato.AnadirParticipacion(contrato.EmpresaContratistaId, _hoy, tratamiento, _usuarioLector, DateTime.UtcNow);
        await db.SaveChangesAsync();
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var nuevo = Documento.DeEmpresa(_empresaPropia, _tipoDeEmpresa, _hoy, VigenciaDocumento.NoCaduca, "y/posterior.pdf");
        tec.Documentos.Add(nuevo);
        await tec.SaveChangesAsync();

        var cola = await ColaDeLaMuestraAsync(ids, cartera);

        cola.Where(d => d.ContratoAccesoId == _sinAutorizacion.Id).Select(d => d.DocumentoOrigenId)
            .Should().BeEquivalentTo([_deEmpresa, nuevo.Id]);
        Guid[] esperados = tratamiento == TratamientoRequisitosReingreso.Conservar
            ? [_deEmpresa, _deTrabajador, nuevo.Id] : [nuevo.Id];
        cola.Where(d => d.ContratoAccesoId == _vigente.Id).Select(d => d.DocumentoOrigenId).Should().BeEquivalentTo(esperados);
    }

    [Fact]
    public async Task La_cola_respeta_la_cartera_las_Asignaciones_confirmadas_y_la_revocacion_del_consentimiento()
    {
        await using var db = Contexto(_lector.Id, _usuarioLector);
        var otroCliente = Empresa.CrearComoCliente("Otro Cliente empresarial", "B10380210", false, null, null);
        var centro = new Centro(otroCliente.Id, otroCliente.Id, "Otro Centro de Trabajo");
        db.Empresas.Add(otroCliente);
        db.Centros.Add(centro);
        await db.SaveChangesAsync();
        var ajeno = ContratoAcceso.Crear(otroCliente.Id, centro.Id, _vigente.EmpresaContratistaId, _hoy, null, null);
        ajeno.VincularTenantContratista(_contratista.Id);
        db.ContratosAcceso.Add(ajeno);
        await db.SaveChangesAsync();
        await PedidosDelCentroDePrueba.PedirAsync(db, centro.Id, _pedidos);
        var autorizacion = await new LectorDocumentosInboundEnBase(db).AutorizacionDelContratoAsync(ajeno.Id);
        (autorizacion?.VigenteHoy).Should().BeTrue("el contrato ajeno solo queda fuera por la cartera");

        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
            _lector.Id, _sinAutorizacion.Id, _sinAutorizacion.CentroId, _ana, _usuarioContratista, DateTime.UtcNow));
        await tec.SaveChangesAsync();
        Guid[] ids = [_vigente.Id, _sinAutorizacion.Id, ajeno.Id];
        var cartera = new AlcanceDatosServiceFalso(clienteIds: [_vigente.ClienteEmpresarialId]);
        var cola = await ColaDeLaMuestraAsync(ids, cartera);
        cola.Select(d => (d.ContratoAccesoId, d.DocumentoOrigenId)).Should().BeEquivalentTo(
            [(_vigente.Id, _deEmpresa), (_vigente.Id, _deTrabajador), (_sinAutorizacion.Id, _deEmpresa)],
            "la Asignación individual de Ana en el segundo contrato sigue pendiente");

        var confirmada = await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync(
            a => a.ContratoAccesoId == _vigente.Id && a.TrabajadorId == _ana);
        confirmada.Retirar(_usuarioContratista, DateTime.UtcNow);
        await tec.SaveChangesAsync();
        var trasRetirada = await ColaDeLaMuestraAsync(ids, cartera);
        trasRetirada.Select(d => (d.ContratoAccesoId, d.DocumentoOrigenId)).Should().BeEquivalentTo(
            [(_vigente.Id, _deEmpresa), (_sinAutorizacion.Id, _deEmpresa)]);

        var consentimiento = await tec.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento);
        consentimiento.Revocar(_usuarioContratista, DateTime.UtcNow);
        await tec.SaveChangesAsync();
        var consultas = new List<string>();
        (await ColaDeLaMuestraAsync(ids, cartera, consultas)).Should().BeEmpty();
        consultas.Should().HaveCount(7, "sin documentos también se comprueba al final que ningún contrato ha cambiado");
        ComprobarFuncionCorrelacionada(consultas[5], "app_inbound_autorizacion_del_contrato");
        consultas[6].Should().Contain("\"ContratosAcceso\"").And.Contain("\"Version\"");
        consultas.Should().NotContain(sql => sql.Contains("app_inbound_documentos_autorizados_v2"));
        (await tec.AccesosLecturaInbound.Select(a => a.ContratoAccesoId).ToListAsync()).Should().BeEquivalentTo(
            [_vigente.Id, _sinAutorizacion.Id, _vigente.Id, _sinAutorizacion.Id],
            "ni el contrato fuera de cartera ni la lectura tras la revocación dejan traza");
    }

    [Fact]
    public async Task El_listado_agrupado_deduplica_y_conserva_el_orden_y_los_metadatos_de_cada_Tenant_TEC()
    {
        await using var db = Contexto(_lector.Id, _usuarioLector);
        var empresa = Empresa.CrearComoContraparte("Segunda Empresa contratista", "B10380202");
        db.Empresas.Add(empresa);
        await db.SaveChangesAsync();
        var segundo = ContratoAcceso.Crear(_vigente.ClienteEmpresarialId, _vigente.CentroId, empresa.Id, _hoy, null, null);
        segundo.VincularTenantContratista(_otroLector.Id);
        db.ContratosAcceso.Add(segundo);
        await db.SaveChangesAsync();

        await using var tec = Contexto(_otroLector.Id, _usuarioOtroLector);
        var propia = await tec.Empresas.SingleAsync(e => e.EsPropia);
        var consentimiento = ConsentimientoLecturaDocumental.Otorgar(_usuarioOtroLector, "v1", DateTime.UtcNow, propia.Id);
        tec.ConsentimientosLecturaDocumental.Add(consentimiento);
        tec.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(_lector.Id, _usuarioOtroLector, DateTime.UtcNow));
        await tec.SaveChangesAsync();

        var lector = new LectorDocumentosInboundEnBase(db);
        Guid[] ids = [segundo.Id, _vigente.Id, _cerrado.Id, _vigente.Id, segundo.Id];
        var sinOriginales = await lector.DocumentosAutorizadosAsync(ids);
        sinOriginales.Keys.Should().Equal(_vigente.Id);
        sinOriginales[_vigente.Id].Select(d => d.DocumentoId).Should().Equal(_deEmpresa, _deTrabajador);
        (await tec.AccesosLecturaInbound.SingleAsync()).ContratoAccesoId.Should().Be(segundo.Id,
            "el listado autorizado sin originales también deja una traza");

        var tipo = await tec.TiposDocumento.SingleAsync(t => t.Nombre == PedidosDelCentroDePrueba.Seguro.Nombre);
        var original = Documento.DeEmpresa(propia.Id, tipo.Id, _hoy, VigenciaDocumento.NoCaduca, "z/empresa.pdf");
        tec.Documentos.Add(original);
        await tec.SaveChangesAsync();
        var subidaPersistida = await tec.Documentos.Where(d => d.Id == original.Id).Select(d => d.CreadoEnUtc).SingleAsync();

        var porContrato = await lector.DocumentosAutorizadosAsync(ids);
        porContrato.Keys.Should().BeEquivalentTo([_vigente.Id, segundo.Id]);
        porContrato[segundo.Id].Should().ContainSingle().Which.DocumentoId.Should().Be(original.Id);
        porContrato[segundo.Id].Single().SubidoUtc.Should().Be(subidaPersistida);
        porContrato[_vigente.Id].Should().Equal(sinOriginales[_vigente.Id]);
        var accesos = await tec.AccesosLecturaInbound.ToListAsync();
        accesos.Should().HaveCount(2).And.OnlyContain(a => a.Tipo == TipoAccesoLecturaInbound.Listado
            && a.ConsentimientoId == consentimiento.Id && a.ContratoAccesoId == segundo.Id);
        (await AccesosEnElTenantPropietarioAsync()).Should().HaveCount(2).And.OnlyContain(
            a => a.Tipo == TipoAccesoLecturaInbound.Listado && a.ContratoAccesoId == _vigente.Id);
        foreach (var id in porContrato.Keys)
        {
            var individual = await lector.DocumentosAutorizadosAsync(id);
            porContrato[id].Should().Equal(individual);
            if (id == segundo.Id)
                individual.Single().SubidoUtc.Should().Be(subidaPersistida);
        }

        var cola = await ColaDeLaMuestraAsync(ids, new AlcanceDatosServiceFalso());
        cola.Select(d => (d.ContratoAccesoId, d.DocumentoOrigenId)).Should().BeEquivalentTo(
            [(_vigente.Id, _deEmpresa), (_vigente.Id, _deTrabajador), (segundo.Id, original.Id)]);
        cola.Single(d => d.DocumentoOrigenId == original.Id).SubidoUtc.Should().Be(subidaPersistida);
        (await tec.AccesosLecturaInbound.CountAsync()).Should().Be(4);
        (await AccesosEnElTenantPropietarioAsync()).Should().HaveCount(4);
    }

    [Fact]
    public async Task Dos_lotes_con_reintentos_entregan_los_originales_y_confirman_ambas_trazas()
    {
        var consultas = new List<string>();
        await using var db = Contexto(_lector.Id, _usuarioLector, consultas: consultas, conReintentos: true);
        db.Database.CreateExecutionStrategy().RetriesOnFailure.Should().BeTrue();
        var lector = new LectorDocumentosInboundEnBase(db) { TamanoLote = 1 };
        Guid[] ids = [_vigente.Id, _sinAutorizacion.Id];

        var entregado = await lector.DocumentosAutorizadosAsync(ids);

        consultas.Count(c => c.Contains("app_inbound_documentos_autorizados_v2", StringComparison.Ordinal)).Should().Be(2);
        entregado.Keys.Should().BeEquivalentTo(ids);
        entregado[_vigente.Id].Select(d => d.DocumentoId).Should().BeEquivalentTo([_deEmpresa, _deTrabajador]);
        entregado[_sinAutorizacion.Id].Select(d => d.DocumentoId).Should().Equal(_deEmpresa);
        (await AccesosEnElTenantPropietarioAsync()).Select(a => a.ContratoAccesoId).Should().BeEquivalentTo(ids);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(4096, true)]
    [InlineData(1, true)]
    public async Task Si_falla_la_traza_del_segundo_contrato_el_listado_agrupado_no_entrega_originales_ni_confirma_la_primera(int? tamanoLote, bool conReintentos)
    {
        var consultas = new List<string>();
        await using var db = Contexto(_lector.Id, _usuarioLector, consultas: consultas, conReintentos: conReintentos);
        (await db.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
        var lector = tamanoLote is { } tamano
            ? new LectorDocumentosInboundEnBase(db) { TamanoLote = tamano }
            : new LectorDocumentosInboundEnBase(db);
        Guid[] ids = [_vigente.Id, _sinAutorizacion.Id];
        foreach (var id in ids)
            ((await lector.AutorizacionDelContratoAsync(id))?.VigenteHoy).Should().BeTrue();
        (await AccesosEnElTenantPropietarioAsync()).Should().BeEmpty();

        // El disparador vive solo en la base exclusiva de esta prueba. PostgreSQL puede listar los contratos
        // en cualquier orden. La segunda inserción ve la primera incluso dentro de la misma sentencia.
        await using (var conexion = new NpgsqlConnection(_cadena))
        {
            await conexion.OpenAsync();
            await EjecutarSinTransaccionAsync(conexion, """
                CREATE FUNCTION public.rechazar_segunda_traza() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM public."AccesosLecturaInbound"
                               WHERE "Tipo" = 'Listado' AND "ContratoAccesoId" <> NEW."ContratoAccesoId") THEN
                        RAISE EXCEPTION 'Fallo provocado en la traza del segundo contrato';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER rechazar_segunda_traza BEFORE INSERT ON public."AccesosLecturaInbound"
                FOR EACH ROW WHEN (NEW."Tipo" = 'Listado') EXECUTE FUNCTION public.rechazar_segunda_traza();
                """);
        }

        IReadOnlyDictionary<Guid, IReadOnlyList<DocumentoInboundDto>>? entregado = null;
        Func<Task> listar = async () =>
        {
            entregado = await lector.DocumentosAutorizadosAsync(ids);
        };

        var fallo = (await listar.Should().ThrowAsync<PostgresException>()).Which;
        fallo.SqlState.Should().Be(PostgresErrorCodes.RaiseException);
        fallo.MessageText.Should().Be("Fallo provocado en la traza del segundo contrato");
        entregado.Should().BeNull();
        if (tamanoLote == 1)
            consultas.Count(c => c.Contains("app_inbound_documentos_autorizados_v2", StringComparison.Ordinal))
                .Should().Be(1, "el primer lote se ejecutó antes de fallar el segundo");
        (await AccesosEnElTenantPropietarioAsync()).Should().BeEmpty(
            "un bucle de lecturas individuales habría confirmado la primera traza antes del fallo");
    }

    [Fact]
    public async Task Mas_de_65535_contratos_se_parametrizan_por_lotes_sin_repetir_ni_perder_identificadores()
    {
        var ids = Enumerable.Range(0, 65_537).Select(_ => Guid.NewGuid()).ToArray();
        var captura = new CapturarLotes();
        await using var db = Contexto(_lector.Id, _usuarioLector, interceptor: captura);
        var lector = new LectorDocumentosInboundEnBase(db);

        // La forma Contains de los filtros de la cola y del Inicio usa un array en este proveedor.
        var sql = db.ContratosAcceso.Where(c => ids.Contains(c.Id)).ToQueryString();
        sql.Should().MatchRegex(@"=\s*ANY\s*\(@");

        await lector.DocumentosAutorizadosAsync([.. ids, ids[0]]);

        captura.Autorizaciones.Order().Should().Equal(ids.Order());
        captura.Listados.Order().Should().Equal(ids.Order());
        captura.Transacciones.Should().ContainSingle().Which.Should().NotBeNull();
    }

    // Se inspeccionan los comandos ya traducidos por Npgsql. Se simulan las filas de autorización para
    // llevar los mismos identificadores hasta el segundo comando sin sembrar 65.537 contratos.
    private sealed class CapturarLotes : DbCommandInterceptor
    {
        public List<Guid> Autorizaciones { get; } = [];
        public List<Guid> Listados { get; } = [];
        public HashSet<DbTransaction?> Transacciones { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var autoriza = command.CommandText.Contains("app_inbound_autorizacion_del_contrato", StringComparison.Ordinal);
            if (!autoriza && !command.CommandText.Contains("app_inbound_documentos_autorizados_v2", StringComparison.Ordinal))
                return ValueTask.FromResult(result);

            command.Parameters.Count.Should().BeInRange(1, 65_535);
            var ids = command.Parameters.Cast<DbParameter>().Select(p => (Guid)p.Value!).ToArray();
            var filas = new System.Data.DataTable();
            filas.Columns.Add("Id", typeof(Guid));
            if (autoriza)
            {
                Autorizaciones.AddRange(ids);
                foreach (var id in ids)
                    filas.Rows.Add(id);
            }
            else
            {
                Listados.AddRange(ids);
                Transacciones.Add(command.Transaction);
            }
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(filas.CreateDataReader()));
        }
    }

    [Fact]
    public async Task La_revocacion_entre_la_autorizacion_y_el_listado_agrupado_no_entrega_originales_ni_deja_traza()
    {
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var consentimiento = await tec.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento);
        var corte = new RevocarAntesDelListado(tec, consentimiento, _usuarioContratista);
        await using var db = Contexto(_lector.Id, _usuarioLector, interceptor: corte);
        var lector = new LectorDocumentosInboundEnBase(db);

        var resultado = await lector.DocumentosAutorizadosAsync([_vigente.Id, _sinAutorizacion.Id]);

        corte.Revocado.Should().BeTrue();
        resultado.Should().BeEmpty();
        (await AccesosEnElTenantPropietarioAsync()).Should().BeEmpty();
    }

    private sealed class RevocarAntesDelListado(CaeManagerDbContext tec, ConsentimientoLecturaDocumental consentimiento,
        Guid usuario) : DbCommandInterceptor
    {
        public bool Revocado { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("app_inbound_documentos_autorizados_v2", StringComparison.Ordinal))
            {
                consentimiento.Revocar(usuario, DateTime.UtcNow);
                await tec.SaveChangesAsync(cancellationToken);
                Revocado = true;
            }
            return result;
        }
    }

    [Fact]
    public async Task Simular_plazos_solo_prioriza_pares_visibles_y_no_duplica_el_listado_entre_Tenants()
    {
        Guid[] ids = [_vigente.Id];
        var cartera = new AlcanceDatosServiceFalso();
        var normal = await ColaDeLaMuestraAsync(ids, cartera);
        normal.Should().HaveCount(2).And.OnlyContain(f => f.PreviaPlazo == null);
        var trabajador = normal.Single(f => f.DocumentoOrigenId == _deTrabajador);
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var inicio = DateTime.UtcNow;
        contexto.PendientesValidacionInbound.Add(PendienteValidacionInbound.Indexar(new(_vigente.Id, _deTrabajador),
            trabajador.TrabajadorId, trabajador.TipoDocumentoId, inicio, trabajador.SubidoUtc));
        await contexto.SaveChangesAsync();
        var regla = new SimulacionPlazosValidacionInbound(InicioPlazoValidacionInbound.Indexacion,
            TimeSpan.FromHours(5), TimeSpan.FromHours(1), [new(_vigente.Id, _deTrabajador, trabajador.SubidoUtc),
                new(_sinAutorizacion.Id, _deEmpresa, normal.Single(f => f.DocumentoOrigenId == _deEmpresa).SubidoUtc)]);
        var simulada = await ColaDeLaMuestraAsync(ids, cartera, simulacion: regla);
        simulada.Select(d => d.DocumentoOrigenId).Should().Equal(_deTrabajador, _deEmpresa);
        simulada[0].PreviaPlazo!.Urgente.Should().BeTrue();
        simulada[0].PreviaPlazo!.LimiteUtc.Should().BeCloseTo(inicio.AddHours(1), TimeSpan.FromMilliseconds(1));
        simulada[1].PreviaPlazo!.Urgente.Should().BeFalse();
        simulada[1].PreviaPlazo!.PlazoAgotado.Should().BeNull();
        (await AccesosEnElTenantPropietarioAsync()).Where(a => a.ContratoAccesoId == _vigente.Id
            && a.Tipo == TipoAccesoLecturaInbound.Listado).Should().HaveCount(2);
    }

    private async Task<IReadOnlyList<DocumentoPendienteInboundDto>> ColaDeLaMuestraAsync(Guid[] ids, AlcanceDatosServiceFalso cartera,
        List<string>? consultas = null, SimulacionPlazosValidacionInbound? simulacion = null)
    {
        var usuario = new CurrentUserServiceFalso(_usuarioLector, Roles.GestorCae, tenantOrigenId: _lector.Id);
        await using var db = Contexto(_lector.Id, usuarioActual: usuario, consultas: consultas);
        var handler = new ObtenerColaValidacionInboundQueryHandler(
            new ContratosDeLaMuestra(db, ids), cartera, usuario, new LectorDocumentosInboundEnBase(db),
            db, db, db, db, db, new AutorizacionInboundQuePermite(), db, indice: db);
        return await handler.Handle(new ObtenerColaValidacionInboundQuery { SimularPlazos = simulacion }, CancellationToken.None);
    }

    [Fact]
    public async Task La_cola_hace_ocho_consultas_y_deja_un_Listado_por_contrato_incluso_sin_pendientes()
    {
        var ids = new[] { _vigente.Id, _sinAutorizacion.Id, _caducada.Id, _sinEmpresa.Id, _revocada.Id };
        var usuario = new CurrentUserServiceFalso(_usuarioLector, Roles.GestorCae, tenantOrigenId: _lector.Id);
        var consultas = new List<string>();
        await using var db = Contexto(_lector.Id, usuarioActual: usuario, consultas: consultas);

        // En los cuatro contratos sin Trabajadores asignados solo se lee el Documento de Empresa. Ya tiene veredicto.
        var tipo = await db.TiposDocumento.SingleAsync(t => t.Nombre == PedidosDelCentroDePrueba.Seguro.Nombre);
        foreach (var id in ids.Skip(1))
            db.EvidenciasInbound.Add(EvidenciaInbound.Registrar(
                new(id, _contratista.Id, _deEmpresa, id), tipo.Id, new(null, "Empresa contratista", "B10380194"),
                _hoy.AddMonths(-1), null, false, null,
                new($"{_lector.Id:N}/{id:N}.pdf", new string('a', 64)), _usuarioLector, DateTime.UtcNow));
        await db.SaveChangesAsync();

        IReadOnlyList<DocumentoPendienteInboundDto>? referencia = null;
        var trazas = ids.Skip(1).ToList();
        (await ColaDeLaMuestraAsync(trazas.ToArray(), new AlcanceDatosServiceFalso())).Should().BeEmpty(
            "todos los originales de estos contratos ya tienen evidencia");
        (await AccesosEnElTenantPropietarioAsync()).Select(a => a.ContratoAccesoId).Should().BeEquivalentTo(trazas);
        foreach (var cantidad in new[] { 1, 3, 5 })
        {
            var contratos = ids.Take(cantidad).ToArray();
            var muestra = new ContratosDeLaMuestra(db, contratos);
            var handler = new ObtenerColaValidacionInboundQueryHandler(
                muestra, new AlcanceDatosServiceFalso(), usuario, new LectorDocumentosInboundEnBase(db),
                db, db, db, db, db, new AutorizacionInboundQuePermite(), db);
            var consulta = new ObtenerColaValidacionInboundQuery();
            await handler.Handle(consulta, CancellationToken.None); // Calentamiento fuera de la medida.
            trazas.AddRange(contratos);
            var tiempos = new double[5];
            for (var i = 0; i < tiempos.Length; i++)
            {
                consultas.Clear();
                var inicio = Stopwatch.GetTimestamp();
                var cola = await handler.Handle(consulta, CancellationToken.None);
                tiempos[i] = Stopwatch.GetElapsedTime(inicio).TotalMilliseconds;

                cola.Select(d => (d.ContratoAccesoId, d.DocumentoOrigenId)).Should().BeEquivalentTo(
                    [(_vigente.Id, _deEmpresa), (_vigente.Id, _deTrabajador)]);
                referencia ??= cola;
                cola.Should().BeEquivalentTo(referencia);
                consultas.Should().HaveCount(8);
                consultas[7].Should().Contain("\"ContratosAcceso\"").And.Contain("\"Version\"");
                ComprobarFuncionCorrelacionada(consultas[5], "app_inbound_autorizacion_del_contrato");
                ComprobarFuncionCorrelacionada(consultas[6], "app_inbound_documentos_autorizados_v2");

                trazas.AddRange(contratos);
                var accesos = await AccesosEnElTenantPropietarioAsync();
                accesos.Should().OnlyContain(a => a.Tipo == TipoAccesoLecturaInbound.Listado && a.ConsentimientoId == _consentimiento);
                accesos.Select(a => a.ContratoAccesoId).Should().BeEquivalentTo(trazas);
            }
            salida.WriteLine($"H-5 con {cantidad} contratos y dos pendientes, {consultas.Count} consultas EF.");
            salida.WriteLine($"Mediana de cinco ejecuciones con {cantidad} contratos, {tiempos.Order().ElementAt(2):F2} ms.");
        }
    }

    private static void ComprobarFuncionCorrelacionada(string consulta, string funcion)
    {
        consulta.Should().ContainEquivalentOf("(VALUES (").And.ContainEquivalentOf("lateral");
        consulta.Split(funcion, StringSplitOptions.None).Should().HaveCount(2, "la función aparece una sola vez");
    }

    // Solo acota los datos de entrada. La consulta conserva los filtros de EF y el lector entre Tenants.
    private sealed class ContratosDeLaMuestra(IContratosAccesoQueryContext contexto, Guid[] ids) : IContratosAccesoQueryContext
    {
        public bool HayTransaccionAbierta => contexto.HayTransaccionAbierta;
        public IQueryable<ContratoAcceso> ContratosAcceso => contexto.ContratosAcceso.Where(c => ids.Contains(c.Id));
        public Task<EfectoRetiradaParticipacionDto?> ContarEfectoRetiradaAsync(
            ContratoAcceso contrato, Guid participacionId, CancellationToken cancellationToken) =>
            ids.Contains(contrato.Id) ? contexto.ContarEfectoRetiradaAsync(contrato, participacionId, cancellationToken)
                : Task.FromResult<EfectoRetiradaParticipacionDto?>(null);
        public IQueryable<Guid> CentrosVigentes => contexto.CentrosVigentes;
        public IQueryable<ActividadContrato> ActividadesContrato => contexto.ActividadesContrato;
        public IQueryable<RiesgoContrato> RiesgosContrato => contexto.RiesgosContrato;
        public Task<IReadOnlyList<AsignacionIndividualConfirmada>> ListarConfirmadasPorLoteAsync(
            IReadOnlyList<FiltroAsignacionesConfirmadas> filtros, CancellationToken cancellationToken,
            bool cotejarIdentidad = false, bool conEmpresaDeBaja = false) =>
            contexto.ListarConfirmadasPorLoteAsync(filtros, cancellationToken, cotejarIdentidad, conEmpresaDeBaja);
        public Task<IReadOnlyList<AsignacionIndividualConfirmada>> ListarAsignacionesConfirmadasAsync(
            Guid tenantTecId, Guid? centroId, Guid? trabajadorId, CancellationToken cancellationToken,
            bool cotejarIdentidad = false, Guid? evidenciaParaEmitir = null, Guid[]? contratosVisibles = null,
            bool conEmpresaDeBaja = false) =>
            contexto.ListarAsignacionesConfirmadasAsync(tenantTecId, centroId, trabajadorId, cancellationToken, cotejarIdentidad, evidenciaParaEmitir, contratosVisibles,
                conEmpresaDeBaja);
        public Task<T> EnInstantaneaDeLecturaAsync<T>(Func<CancellationToken, Task<T>> lectura, CancellationToken cancellationToken = default) =>
            contexto.EnInstantaneaDeLecturaAsync(lectura, cancellationToken);
    }
}
