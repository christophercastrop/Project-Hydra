using System.Diagnostics;
using CaeManager.Application.Asignaciones.Commands.CrearAsignacion;
using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Commands.CrearCentro;
using CaeManager.Application.Centros.Commands.EditarCentro;
using CaeManager.Application.Centros.Commands.EliminarCentro;
using CaeManager.Application.Centros.Commands.EliminarCentros;
using CaeManager.Application.Clientes.Commands.EliminarCliente;
using CaeManager.Application.Clientes.Commands.EliminarClientes;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Importacion;
using CaeManager.Application.Importacion.Commands.EjecutarImportacionCombinada;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Importacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Importacion;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.IntegrationTests.Centros;

/// <summary>
/// El alta de un Centro con la baja de su Cliente empresarial, y la baja de un Centro con el alta de una Asignación, con
/// PostgreSQL y en los dos órdenes. Una transacción testigo retiene el candado hasta que las dos operaciones lo esperan, y se
/// ponen en la cola de una en una: PostgreSQL las despierta en ese orden. Sin el candado, una terminaría sin esperar y la
/// prueba falla ahí.
/// </summary>
public class AltaYBajaDeCentroALaVezTests : IAsyncLifetime
{
    private const string EspacioAltas = "app.altas_acreditacion_empresa:";
    private static readonly DateOnly Alta = new(2026, 1, 15);

    private readonly string _conexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private Guid _cliente;
    private Guid _contratista;
    private Guid _trabajador;

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
        var cliente = Empresa.CrearComoCliente("Conservas Ficticias, S.A.", "B12345674", false, null, null);
        var contratista = new Empresa("Montajes Ficticios, S.L.", "B87654323");
        contexto.Empresas.AddRange(cliente, contratista);
        await contexto.SaveChangesAsync();
        var trabajador = Trabajador.DeEmpresa(contratista.Id, "Ana", "García", "77189989B");
        contexto.Trabajadores.Add(trabajador);
        await contexto.SaveChangesAsync();
        (_cliente, _contratista, _trabajador) = (cliente.Id, contratista.Id, trabajador.Id);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_conexion);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task El_alta_de_un_Centro_y_la_baja_de_su_Cliente_empresarial_no_confirman_las_dos(bool lote, bool primeroLaBaja)
    {
        Func<Task<bool>> alta = CrearCentroAsync, baja = () => DarDeBajaClienteAsync(lote);

        var (primera, segunda) = await EnOrdenAsync(
            CandadoEmpresaPropia.Espacio, primeroLaBaja ? baja : alta, primeroLaBaja ? alta : baja);

        primera.Should().BeTrue();
        segunda.Should().BeFalse("decide con lo que confirmó la primera");
        await using var lectura = CrearContexto();
        (await lectura.Centros.AnyAsync(c => c.ClienteId == _cliente))
            .Should().Be(await lectura.Empresas.AnyAsync(e => e.Id == _cliente), "un Centro activo tiene su Cliente empresarial activo");
    }

    /// <summary>La carga masiva y el alta a mano del mismo Centro, a la vez: queda uno, el de la primera.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_importacion_combinada_y_el_alta_del_mismo_Centro_dejan_uno_solo(bool primeroLaImportacion)
    {
        Func<Task<bool>> alta = CrearCentroAsync, importacion = ImportarCentroAsync;

        var (primera, segunda) = await EnOrdenAsync(CandadoEmpresaPropia.Espacio,
            primeroLaImportacion ? importacion : alta, primeroLaImportacion ? alta : importacion);

        primera.Should().BeTrue();
        segunda.Should().BeFalse("al tomar el candado, el Centro ya existe");
        await using var lectura = CrearContexto();
        (await lectura.Centros.CountAsync(c => c.ClienteId == _cliente && c.Nombre == "Planta nueva")).Should().Be(1);
    }

    /// <summary>Con las dos cargas en espera, «Reemplazar» entra primero. En serie se prueban los dos órdenes.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Fusionar_no_confirma_un_Centro_sin_la_Relacion_Empresarial_pedida(bool? primeroReemplazarEnSerie)
    {
        await using (var siembra = CrearContexto())
        {
            siembra.RelacionesEmpresariales.Add(RelacionEmpresarial.Crear(_contratista, _cliente, DateTime.UtcNow.AddDays(-1)));
            await siembra.SaveChangesAsync();
        }

        var quitar = await AnalizarEmpresasAsync(conCentro: false);
        var asociar = await AnalizarEmpresasAsync(conCentro: true);
        quitar.OperacionId.Should().NotBe(asociar.OperacionId);
        quitar.Empresas.Single().ClientesConRelacion.Should().Equal(_cliente);
        quitar.Empresas.Single().ClientesAsociados.Should().BeEmpty();
        asociar.Empresas.Single().ClientesAsociados.Should().Equal("Conservas Ficticias, S.A.");
        asociar.Centros.Should().ContainSingle();

        async Task<bool> ConfirmarAsync(PlanImportacionCombinadaDto plan, bool reemplazar)
        {
            await using var contexto = CrearContexto();
            var resultado = await Importador(contexto).Handle(
                new EjecutarImportacionCombinadaCommand(plan, reemplazar), CancellationToken.None);
            if (resultado.EsFallido)
                resultado.Error.Codigo.Should().Be("Importacion.RelacionCerradaAlConfirmar");
            return resultado.EsExitoso;
        }

        Task<bool> ReemplazarAsync() => ConfirmarAsync(quitar, true);
        Task<bool> FusionarAsync() => ConfirmarAsync(asociar, false);

        if (primeroReemplazarEnSerie is null)
        {
            var (reemplazo, fusion) = await EnOrdenAsync(CandadoEmpresaPropia.Espacio, ReemplazarAsync, FusionarAsync);
            reemplazo.Should().BeTrue();
            fusion.Should().BeFalse();
        }
        else if (primeroReemplazarEnSerie.Value)
        {
            (await ReemplazarAsync()).Should().BeTrue();
            (await FusionarAsync()).Should().BeTrue();
        }
        else
        {
            (await FusionarAsync()).Should().BeTrue();
            (await ReemplazarAsync()).Should().BeTrue();
        }

        await using var lectura = CrearContexto();
        var marcas = new OperacionImportacionRepository(lectura);
        var fusionConfirmada = primeroReemplazarEnSerie.HasValue;
        (await marcas.ExisteAsync(quitar.OperacionId)).Should().BeTrue();
        (await marcas.ExisteAsync(asociar.OperacionId)).Should().Be(fusionConfirmada);
        (await lectura.Centros.CountAsync()).Should().Be(fusionConfirmada ? 1 : 0);
        var relaciones = await lectura.RelacionesEmpresariales
            .Where(r => r.ProveedoraId == _contratista && r.ClienteId == _cliente).ToListAsync();
        relaciones.Count(r => r.VigenciaHasta == null).Should().Be(fusionConfirmada ? 1 : 0);
        relaciones.Count(r => r.VigenciaHasta != null).Should().Be(primeroReemplazarEnSerie == false ? 0 : 1);
    }

    private async Task<PlanImportacionCombinadaDto> AnalizarEmpresasAsync(bool conCentro)
    {
        const string propia = "Montajes Ficticios, S.L.";
        const string clienteEmpresarial = "Conservas Ficticias, S.A.";
        using var libro = LibroCombinadoEnBlanco.Crear();
        var empresas = libro.Worksheets.Worksheet("Empresas");
        empresas.Cell(2, 1).Value = propia;
        if (conCentro)
        {
            empresas.Cell(2, 2).Value = clienteEmpresarial;
            var centros = libro.Worksheets.Worksheet("Centros");
            centros.Cell(2, 1).Value = "Planta nueva";
            centros.Cell(2, 2).Value = clienteEmpresarial;
            centros.Cell(2, 3).Value = propia;
        }

        using var flujo = new MemoryStream();
        libro.SaveAs(flujo);
        flujo.Position = 0;
        await using var contexto = CrearContexto();
        return await new ClosedXmlPlantillaCombinadaService(contexto, contexto, contexto, Limite(contexto))
            .AnalizarAsync(flujo, null);
    }

    /// <summary>Un Centro toma el nombre que a la vez estrena otro, dado de alta a mano o en una carga masiva: lo tiene uno solo.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Renombrar_un_Centro_y_dar_de_alta_otro_con_ese_nombre_dejan_uno_solo(bool enUnaCarga, bool primeroElAlta)
    {
        var centro = await SembrarCentroAsync();
        Func<Task<bool>> alta = enUnaCarga ? ImportarCentroAsync : CrearCentroAsync, cambio = () => RenombrarCentroAsync(centro, "Planta nueva");

        var (primera, segunda) = await EnOrdenAsync(
            CandadoEmpresaPropia.Espacio, primeroElAlta ? alta : cambio, primeroElAlta ? cambio : alta);

        primera.Should().BeTrue();
        segunda.Should().BeFalse("al tomar el candado, el nombre ya está en uso");
        await using var lectura = CrearContexto();
        (await lectura.Centros.CountAsync(c => c.ClienteId == _cliente && c.Nombre == "Planta nueva")).Should().Be(1);
    }

    /// <summary>
    /// Editar sin cambiar el nombre no espera a quien tiene el candado. Si a la vez otra persona renombra el Centro, la fila ya no
    /// es la leída y no se guarda: el nombre anterior, que otro Centro puede haber tomado, no vuelve.
    /// </summary>
    [Fact]
    public async Task Editar_sin_cambiar_el_nombre_no_espera_el_candado_y_no_deshace_un_cambio_de_nombre_a_la_vez()
    {
        var centro = await SembrarCentroAsync();
        var clave = CandadoEmpresaPropia.Espacio + _tenant;
        await using (var testigo = CrearContexto())
        await using (await testigo.Database.BeginTransactionAsync())
        {
            await testigo.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({clave}, 0))");
            (await RenombrarCentroAsync(centro, " PLANTA de siempre ").WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        }

        await using (var contexto = CrearContexto())
        {
            var leido = await new CentroRepository(contexto).ObtenerPorIdAsync(centro);
            (await RenombrarCentroAsync(centro, "Planta trasladada")).Should().BeTrue();
            leido!.Actualizar(leido.Nombre, null, null, "Marta", null);
            await FluentActions.Awaiting(() => contexto.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();
        }

        await using var lectura = CrearContexto();
        (await lectura.Centros.SingleAsync(c => c.Id == centro)).Nombre.Should().Be("Planta trasladada");
    }

    /// <summary>La base compara el texto tal cual: con un espacio al final serían dos nombres, y se guardan iguales.</summary>
    [Fact]
    public async Task Un_espacio_al_final_no_deja_dos_Centros_con_el_mismo_nombre()
    {
        var centro = await SembrarCentroAsync();
        (await CrearCentroAsync()).Should().BeTrue();

        await using (var contexto = CrearContexto())
            (await CrearCentroAsync(contexto, "Planta nueva ")).Should().BeFalse();
        (await RenombrarCentroAsync(centro, "PLANTA nueva ")).Should().BeFalse();

        await using var lectura = CrearContexto();
        (await lectura.Centros.Select(c => c.Nombre).ToListAsync()).Should().BeEquivalentTo("Planta nueva", "Planta de siempre");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task La_baja_de_un_Centro_y_el_alta_de_una_Asignacion_no_dejan_una_activa(bool lote, bool primeroLaBaja)
    {
        var centro = await SembrarCentroAsync();
        Func<Task<bool>> alta = () => AsignarAsync(centro), baja = () => DarDeBajaCentroAsync(centro, lote);

        var (primera, segunda) = await EnOrdenAsync(EspacioAltas, primeroLaBaja ? baja : alta, primeroLaBaja ? alta : baja);

        primera.Should().BeTrue();
        segunda.Should().Be(!primeroLaBaja, "a un Centro de baja no se asigna, y la baja cierra la Asignación que ya estaba");
        await using var lectura = CrearContexto();
        (await lectura.Centros.AnyAsync(c => c.Id == centro)).Should().BeFalse();
        (await lectura.Asignaciones.CountAsync(a => a.CentroId == centro && a.FechaBaja == null)).Should().Be(0);
        (await lectura.Asignaciones.CountAsync(a => a.CentroId == centro)).Should().Be(primeroLaBaja ? 0 : 1);
    }

    [Fact]
    public async Task La_baja_cierra_la_Asignacion_que_el_contexto_recordaba_cerrada_y_otra_sesion_reabrio()
    {
        var centro = await SembrarCentroAsync();
        await using var contexto = CrearContexto();
        var asignacion = new Asignacion(_trabajador, centro, Alta);
        asignacion.DarDeBaja(Alta.AddDays(10));
        contexto.Asignaciones.Add(asignacion);
        await contexto.SaveChangesAsync();
        await using (var otra = CrearContexto())
        {
            (await otra.Asignaciones.SingleAsync(a => a.Id == asignacion.Id)).ReactivarAlta();
            await otra.SaveChangesAsync();
        }

        (await DarDeBajaCentroAsync(centro, lote: false, contexto)).Should().BeTrue();

        await using var lectura = CrearContexto();
        (await lectura.Asignaciones.SingleAsync(a => a.Id == asignacion.Id)).EstaActiva.Should().BeFalse();
    }

    /// <summary>
    /// PostgreSQL confirma la baja y la respuesta no llega. Antes de que se repita, otra persona restaura el Centro y asigna a un
    /// Trabajador: el reintento reconoce lo ya confirmado y no deshace nada de eso.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_se_pierde_la_respuesta_del_COMMIT_la_baja_no_se_repite_sobre_lo_que_otra_persona_hizo_despues(bool lote)
    {
        var centro = await SembrarCentroAsync();
        var perdida = new PerdidaDeRespuestaDelCommit(async () =>
        {
            await using var otra = CrearContexto();
            var restaurado = await otra.Centros.IgnoreQueryFilters().SingleAsync(c => c.Id == centro);
            restaurado.EstaEliminado.Should().BeTrue("control: la baja se confirmó");
            restaurado.Restaurar();
            await otra.SaveChangesAsync();
            (await AsignarAsync(centro)).Should().BeTrue();
        });
        await using var contexto = CrearContexto(perdida);

        var eliminado = await DarDeBajaCentroAsync(centro, lote, contexto);

        perdida.IntercaladaTerminada.Should().BeTrue("control: la restauración terminó antes de perder la respuesta");
        perdida.IntentosDeConfirmacion.Should().Be(1, "lo confirmado no se repite");
        eliminado.Should().BeTrue();
        await using var lectura = CrearContexto();
        (await lectura.Centros.AnyAsync(c => c.Id == centro)).Should().BeTrue();
        (await lectura.Asignaciones.SingleAsync(a => a.CentroId == centro)).EstaActiva.Should().BeTrue();
    }

    /// <summary>La base deshizo el primer intento: el reintento da la baja y cierra las Asignaciones una sola vez.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_el_primer_COMMIT_no_llega_a_enviarse_la_baja_se_repite_entera(bool lote)
    {
        var centro = await SembrarCentroAsync();
        (await AsignarAsync(centro)).Should().BeTrue();
        var perdida = new PerdidaDeRespuestaDelCommit(fallarPrimerIntento: true);
        await using var contexto = CrearContexto(perdida);

        (await DarDeBajaCentroAsync(centro, lote, contexto)).Should().BeTrue();

        perdida.IntentosDeConfirmacion.Should().Be(2);
        await using var lectura = CrearContexto();
        (await lectura.Centros.AnyAsync(c => c.Id == centro)).Should().BeFalse();
        (await lectura.Asignaciones.SingleAsync(a => a.CentroId == centro)).EstaActiva.Should().BeFalse();
        (await lectura.RegistrosAuditoria.CountAsync(r => r.EntidadId == centro))
            .Should().Be(1, "el intento deshecho no deja rastro de una baja");
    }

    /// <summary>El alta queda guardada una vez, tanto si el primer COMMIT no llegó como si llegó y se perdió su respuesta.</summary>
    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public async Task Un_fallo_pasajero_al_confirmar_el_alta_deja_un_solo_Centro(bool deshecho, int confirmaciones)
    {
        var perdida = new PerdidaDeRespuestaDelCommit(fallarPrimerIntento: deshecho);
        await using var contexto = CrearContexto(perdida);

        (await CrearCentroAsync(contexto)).Should().BeTrue();

        perdida.IntentosDeConfirmacion.Should().Be(confirmaciones);
        await using var lectura = CrearContexto();
        (await lectura.Centros.CountAsync(c => c.Nombre == "Planta nueva")).Should().Be(1);
    }

    /// <summary>
    /// Con los reintentos de la aplicación, quien encuentra el candado ocupado responde al cabo de un tope y no lo multiplica. El
    /// tope se quita al tomar el candado: la operación que lo tiene no queda limitada.
    /// </summary>
    [Theory]
    [InlineData(CandadoEmpresaPropia.Espacio)]
    [InlineData(EspacioAltas)]
    public async Task Quien_espera_mas_que_el_tope_recibe_un_aviso_y_no_ejecuta_nada(string espacio)
    {
        await using var contexto = CrearContexto(conReintentos: true);
        string? topeDentro = null;
        var ejecutadas = 0;
        async Task<Result> OperacionAsync(CancellationToken ct)
        {
            ejecutadas++;
            topeDentro = await contexto.Database.SqlQuery<string>($"""SELECT current_setting('lock_timeout') AS "Value" """).SingleAsync(ct);
            return Result.Exito();
        }

        Task<Result> BajoElCandadoAsync() => espacio == EspacioAltas
            ? Serializacion(contexto).EjecutarConRecuperacionAsync(OperacionAsync)
            : Limite(contexto).SerializarConRecuperacionAsync(OperacionAsync);

        var clave = espacio + _tenant;
        await using var testigo = CrearContexto();
        await using (var transaccion = await testigo.Database.BeginTransactionAsync())
        {
            await testigo.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({clave}, 0))");
            var espera = Stopwatch.StartNew();

            var resultado = await BajoElCandadoAsync().WaitAsync(TimeSpan.FromSeconds(60));

            resultado.Error.Should().Be(ErroresGuardadoSimultaneo.OtroGuardadoEnCurso);
            espera.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(15)).And.BeLessThan(TimeSpan.FromSeconds(38), "una sola espera");
            ejecutadas.Should().Be(0);
        }

        (await BajoElCandadoAsync()).EsExitoso.Should().BeTrue("libre el candado, el mismo contexto sirve para volver a intentarlo");
        ejecutadas.Should().Be(1);
        topeDentro.Should().Be("0", "el tope es solo de la espera");
    }

    private async Task<(bool Primera, bool Segunda)> EnOrdenAsync(string espacio, Func<Task<bool>> primera, Func<Task<bool>> segunda)
    {
        var clave = espacio + _tenant;
        await using var testigo = CrearContexto();
        await using var transaccion = await testigo.Database.BeginTransactionAsync();
        await testigo.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({clave}, 0))");

        var una = primera();
        var esperaUna = await EsperanElCandadoAsync(clave, 1, una);
        var otra = segunda();
        var esperanDos = await EsperanElCandadoAsync(clave, 2, una, otra);
        await transaccion.CommitAsync();

        var resultados = await Task.WhenAll(una, otra);
        (esperaUna && esperanDos).Should().BeTrue("las dos comprueban y guardan bajo el mismo candado");
        return (resultados[0], resultados[1]);
    }

    private async Task<bool> EsperanElCandadoAsync(string clave, int esperados, params Task[] operaciones)
    {
        await using var lectura = CrearContexto();
        for (var intento = 0; intento < 300 && !operaciones.Any(o => o.IsCompleted); intento++)
        {
            var esperando = await lectura.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value"
                FROM pg_locks l
                JOIN pg_database d ON d.oid = l.database
                WHERE l.locktype = 'advisory' AND NOT l.granted AND d.datname = current_database()
                  AND ((l.classid::bigint << 32) | l.objid::bigint) = hashtextextended({clave}, 0)
                """).SingleAsync();
            if (esperando >= esperados) return true;
            await Task.Delay(100);
        }

        return false;
    }

    private async Task<bool> CrearCentroAsync()
    {
        await using var contexto = CrearContexto();
        return await CrearCentroAsync(contexto);
    }

    private async Task<bool> CrearCentroAsync(CaeManagerDbContext contexto, string nombre = "Planta nueva") =>
        (await new CrearCentroCommandHandler(new CentroRepository(contexto), contexto,
                new RequisitosMinimosDeCentro(contexto, new TipoDocumentoCentroRepository(contexto)), new AlcanceDatosServiceFalso(), contexto,
                Limite(contexto), new InvalidadorAlcanceInerte())
            .Handle(new CrearCentroCommand(_cliente, _contratista, nombre, null, null, null, null), CancellationToken.None))
            .EsExitoso;

    private async Task<bool> ImportarCentroAsync()
    {
        await using var contexto = CrearContexto();
        var centro = new CentroImportadoDto(
            "Planta nueva", "Conservas Ficticias, S.A.", "Montajes Ficticios, S.L.", null, null, null, null, YaExiste: false);
        var resultado = await Importador(contexto)
            .Handle(new EjecutarImportacionCombinadaCommand(
                new PlanImportacionCombinadaDto(Guid.NewGuid(), [], [], [centro], [], [], []), ReemplazarExistentes: false), CancellationToken.None);
        if (resultado.EsFallido)
            resultado.Error.Codigo.Should().Be(ErroresCargaMasiva.CentroCreadoAlConfirmar.Codigo);
        return resultado.EsExitoso && resultado.Valor.CentrosCreados == 1;
    }

    private EjecutarImportacionCombinadaCommandHandler Importador(CaeManagerDbContext contexto) =>
        new(new EmpresaRepository(contexto),
            new RelacionEmpresarialRepository(contexto), new CentroRepository(contexto), new TrabajadorRepository(contexto),
            contexto, contexto, contexto, new OperacionImportacionRepository(contexto),
            new AutorizacionEscrituraEfectivaFalsa(), new AlcanceDatosServiceFalso(), Limite(contexto),
            new RequisitosMinimosDeCentro(contexto, new TipoDocumentoCentroRepository(contexto)),
            new CaeManager.Application.RelacionesEmpresariales.GuardDeCierreDeArista(contexto, contexto, contexto));

    private async Task<bool> RenombrarCentroAsync(Guid centro, string nombre)
    {
        await using var contexto = CrearContexto();
        var resultado = await new EditarCentroCommandHandler(new CentroRepository(contexto), new AlcanceDatosServiceFalso(), contexto,
                contexto, Limite(contexto), new InvalidadorAlcanceInerte())
            .Handle(new EditarCentroCommand(centro, nombre, null, null, null, null), CancellationToken.None);
        if (resultado.EsFallido)
            resultado.Error.Codigo.Should().Be("Centro.NombreDuplicado");
        return resultado.EsExitoso;
    }

    private async Task<bool> DarDeBajaClienteAsync(bool lote)
    {
        await using var contexto = CrearContexto();
        var repositorio = new EmpresaRepository(contexto);
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid());
        if (lote)
            return (await new EliminarClientesCommandHandler(repositorio, new AlcanceDatosServiceFalso(), contexto, usuario,
                Limite(contexto), new InvalidadorAlcanceInerte()).Handle(new([_cliente]), CancellationToken.None)).Valor.Eliminados == 1;
        return (await new EliminarClienteCommandHandler(repositorio, new AlcanceDatosServiceFalso(), contexto, usuario,
            Limite(contexto), new InvalidadorAlcanceInerte()).Handle(new(_cliente), CancellationToken.None)).EsExitoso;
    }

    private async Task<bool> AsignarAsync(Guid centro)
    {
        await using var contexto = CrearContexto();
        var alcance = new AlcanceDatosServiceFalso();
        var autoridad = new AutoridadAsignacionesService(contexto,
            new CurrentUserServiceFalso(Guid.NewGuid(), Roles.Administrador), alcance, new SesionPrivilegiadaAusente());
        return (await new CrearAsignacionCommandHandler(new AsignacionRepository(contexto), autoridad,
                AltaAcreditacionesDePrueba.Con(contexto), contexto, Serializacion(contexto), new InvalidadorAlcanceInerte())
            .Handle(new CrearAsignacionCommand(_trabajador, centro, Alta), CancellationToken.None)).EsExitoso;
    }

    private async Task<bool> DarDeBajaCentroAsync(Guid centro, bool lote)
    {
        await using var contexto = CrearContexto();
        return await DarDeBajaCentroAsync(centro, lote, contexto);
    }

    private async Task<bool> DarDeBajaCentroAsync(Guid centro, bool lote, CaeManagerDbContext contexto)
    {
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid());
        if (lote)
            return (await new EliminarCentrosCommandHandler(new CentroRepository(contexto), new AsignacionRepository(contexto),
                    new AlcanceDatosServiceFalso(), contexto, usuario, Serializacion(contexto), new InvalidadorAlcanceInerte())
                .Handle(new EliminarCentrosCommand([centro]), CancellationToken.None)).Valor.Eliminados == 1;
        return (await new EliminarCentroCommandHandler(new CentroRepository(contexto), new AsignacionRepository(contexto),
                new AlcanceDatosServiceFalso(), contexto, usuario, Serializacion(contexto), new InvalidadorAlcanceInerte())
            .Handle(new EliminarCentroCommand(centro), CancellationToken.None)).EsExitoso;
    }

    private async Task<Guid> SembrarCentroAsync()
    {
        await using var contexto = CrearContexto();
        var centro = new Centro(_cliente, _contratista, "Planta de siempre");
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();
        return centro.Id;
    }

    private LimiteEmpresaPropia Limite(CaeManagerDbContext contexto) =>
        new(contexto, Actual(), new AlertaOperativaInerte(),
            new CandadoEmpresaPropia(contexto, new TransaccionDeComando(contexto), Actual()));

    private SerializacionAltasAcreditacionEmpresa Serializacion(CaeManagerDbContext contexto) =>
        new(contexto, new TransaccionDeComando(contexto), Actual());

    private TenantActualAmbiental Actual() => new() { TenantId = _tenant };

    private CaeManagerDbContext CrearContexto(PerdidaDeRespuestaDelCommit? perdida = null, bool conReintentos = false)
    {
        var actual = Actual();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_conexion, o =>
            {
                o.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                if (perdida is not null || conReintentos) o.EnableRetryOnFailure();
            });
        // Como en la aplicación: la auditoría va delante del sellado, que pone su Tenant, y cada guardado comprueba la versión de la fila.
        if (perdida is not null)
            opciones.AddInterceptors(new AuditoriaInterceptor(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(Guid.NewGuid()))));
        opciones.AddInterceptors(new TenantSelladoInterceptor(actual), new ConcurrenciaOptimistaInterceptor());
        if (perdida is not null)
            opciones.AddInterceptors(perdida);
        return new CaeManagerDbContext(opciones.Options, new EphemeralDataProtectionProvider(), actual);
    }
}
