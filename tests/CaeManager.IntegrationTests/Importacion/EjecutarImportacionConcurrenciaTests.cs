using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Importacion;
using CaeManager.Application.Importacion.Commands.EjecutarImportacion;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Importacion;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Importacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using ClosedXML.Excel;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.IntegrationTests.Importacion;

/// <summary>
/// REC-108 (DEC-20): dos confirmaciones concurrentes de la MISMA operación de
/// importación (mismo <c>OperacionId</c>) no pueden materializar el mismo
/// documento dos veces — la deduplicación en memoria que ya tenía
/// EjecutarImportacionCommandHandler solo protegía contra reimportar en
/// SERIE, no contra dos circuitos confirmando a la vez el mismo plan. La
/// defensa ahora es el índice único de <c>(TenantId, OperacionId)</c> sobre
/// <see cref="Domain.Importacion.OperacionImportacion"/> — ver el comentario
/// de EjecutarImportacionCommand.cs para el diseño completo.
///
/// Mismo patrón que
/// <c>AutoConcederPrivilegioTests.Dos_arranques_simultaneos_dejan_exactamente_una_concesion_fundacional</c>:
/// <c>Barrier(2)</c> + <c>Task.Run</c> — un método async se ejecuta en el
/// hilo del llamante hasta su primer <c>await</c>, así que sin <c>Task.Run</c>
/// la primera invocación se queda esperando en <c>SignalAndWait()</c> a un
/// segundo participante que nunca llega a crearse.
/// </summary>
public class EjecutarImportacionConcurrenciaTests : IAsyncLifetime
{
    private const string Dni = "12345678Z";
    private const string DniSinTrabajadorActivo = "87654321X";
    private const string NombreTipoDocumento = "Certificado de aptitud médica";

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly TenantActualAmbiental _tenantActual = new() { TenantId = Guid.NewGuid() };
    private Guid _trabajadorId;
    private Guid _tipoDocumentoId;

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();

        var empresa = new Empresa("Empresa Concurrencia Importación S.L.");
        contexto.Empresas.Add(empresa);
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Marta", "Ruiz", Dni);
        contexto.Trabajadores.Add(trabajador);
        var tipoDocumento = new TipoDocumento(NombreTipoDocumento, 12, aplicaVencimientoAutomatico: true, orden: 1, AmbitoAplicacion.Trabajador);
        contexto.TiposDocumento.Add(tipoDocumento);
        await contexto.SaveChangesAsync();

        _trabajadorId = trabajador.Id;
        _tipoDocumentoId = tipoDocumento.Id;
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Dos_confirmaciones_concurrentes_de_la_misma_operacion_dejan_un_solo_documento()
    {
        var plan = new PlanImportacionDto(
            OperacionId: Guid.NewGuid(),
            ClientesCentros: [], Empresas: [], Trabajadores: [],
            Documentos: [new DocumentoImportadoDto(Dni, NombreTipoDocumento, new DateOnly(2026, 2, 1), YaExiste: false)],
            Asignaciones: [], Advertencias: [], Omitidos: []);

        var barrera = new Barrier(2);

        Task<ResultadoImportacionDto> ConfirmarAsync() => Task.Run(async () =>
        {
            barrera.SignalAndWait();
            await using var contexto = CrearContexto();
            var resultado = await ConstruirHandler(contexto).Handle(new EjecutarImportacionCommand(plan), CancellationToken.None);
            return resultado.Valor;
        });

        var resultados = await Task.WhenAll(ConfirmarAsync(), ConfirmarAsync());

        resultados.Sum(r => r.DocumentosCreados).Should().Be(1,
            "el plan solo pedía un documento — solo una de las dos confirmaciones puede haberlo creado");
        resultados.Count(r => r.DocumentosCreados == 0).Should().Be(1,
            "la perdedora de la carrera vuelve con un resultado idempotente, no una excepción cruda");

        await using var verificacion = CrearContexto();
        (await verificacion.Documentos.CountAsync(d => d.TrabajadorId == _trabajadorId && d.TipoDocumentoId == _tipoDocumentoId))
            .Should().Be(1, "confirmar la misma operación dos veces en paralelo no puede dejar dos documentos donde el plan pedía uno");
    }

    /// <summary>
    /// Blazor Server comparte un único <c>DbContext</c> por circuito
    /// (Importacion.razor.cs / PuertaAccesoDatos): tras confirmar, el wizard
    /// dispara <c>RegistrarHistorialImportacionCommand</c> sobre el MISMO
    /// contexto. Si el perdedor de la carrera de REC-108 dejara su plan a medio
    /// construir en el <c>ChangeTracker</c> (un <c>SaveChangesAsync</c> fallido
    /// NO revierte el estado <c>Added</c> en memoria, solo la transacción), ese
    /// guardado de historial —completamente ajeno a la importación— arrastraría
    /// esas entidades e intentaría persistirlas también, repitiendo el mismo
    /// choque de unicidad sin que nadie lo esperase.
    ///
    /// Tiene que ser una carrera REAL (Barrier, igual que el primer test): con
    /// dos ejecuciones en serie, la segunda vería la operación ya confirmada en
    /// el pre-check de <c>ExisteAsync</c> y nunca llegaría al choque de
    /// unicidad de <c>GuardarSiOperacionNuevaAsync</c> — ahí NO hay nada que
    /// limpiar, así que el test no probaría nada (lo confirmó una mutación:
    /// quitar el <c>ChangeTracker.Clear()</c> real seguía dando verde con dos
    /// ejecuciones en serie).
    /// </summary>
    [Fact]
    public async Task Perder_la_confirmacion_no_deja_el_contexto_compartido_envenenado_para_el_siguiente_guardado()
    {
        var plan = new PlanImportacionDto(
            OperacionId: Guid.NewGuid(),
            ClientesCentros: [], Empresas: [], Trabajadores: [],
            Documentos: [new DocumentoImportadoDto(Dni, NombreTipoDocumento, new DateOnly(2026, 2, 1), YaExiste: false)],
            Asignaciones: [], Advertencias: [], Omitidos: []);

        var barrera = new Barrier(2);

        Task<(CaeManagerDbContext Contexto, ResultadoImportacionDto Resultado)> ConfirmarAsync() => Task.Run(async () =>
        {
            barrera.SignalAndWait();
            var contexto = CrearContexto();
            var resultado = await ConstruirHandler(contexto).Handle(new EjecutarImportacionCommand(plan), CancellationToken.None);
            return (contexto, resultado.Valor);
        });

        var resultados = await Task.WhenAll(ConfirmarAsync(), ConfirmarAsync());

        resultados.Sum(r => r.Resultado.DocumentosCreados).Should().Be(1, "el plan solo pedía un documento");
        await using var contextoGanador = resultados.Single(r => r.Resultado.DocumentosCreados == 1).Contexto;
        await using var contextoPerdedor = resultados.Single(r => r.Resultado.DocumentosCreados == 0).Contexto;

        // Un guardado completamente ajeno a la importación, sobre el MISMO
        // contexto que acaba de perder la carrera — exactamente lo que dispara
        // RegistrarHistorialImportacionCommand justo después en producción.
        contextoPerdedor.HistorialImportaciones.Add(
            HistorialImportacion.Exito("Test", "archivo.xlsx", Guid.NewGuid(), 0, 0, 0));
        var guardarHistorial = () => contextoPerdedor.SaveChangesAsync();

        await guardarHistorial.Should().NotThrowAsync(
            "el contexto compartido no puede quedar envenenado tras perder la carrera de idempotencia");

        await using var verificacion = CrearContexto();
        (await verificacion.Documentos.CountAsync(d => d.TrabajadorId == _trabajadorId && d.TipoDocumentoId == _tipoDocumentoId))
            .Should().Be(1, "el guardado del historial, ajeno a la importación, no debe colar un segundo documento");
    }

    /// <summary>
    /// Si algo revienta DESPUÉS de registrar la marca de operación pero ANTES
    /// del <c>SaveChangesAsync</c> final, esa marca no puede colarse igualmente
    /// en el siguiente guardado del mismo contexto compartido — dejaría la
    /// operación "confirmada" sin haberse confirmado de verdad, y un reintento
    /// legítimo se quedaría creyendo para siempre que ya se hizo.
    ///
    /// El disparador tiene que ocurrir justo ahí: la consulta de DNI en Papelera
    /// corre tras registrar la marca y antes de los bucles por fila, que sí
    /// tienen su propio <c>catch (ArgumentException)</c>. Los nombres que solo
    /// difieren en mayúsculas ya no sirven: desde C-06 omiten la fila, no lanzan.
    /// Un <c>CancellationToken</c> ya cancelado tampoco sirve para esto: se descubre
    /// en el pre-check de <c>ExisteAsync</c>, antes incluso de registrar la
    /// marca, así que no ejercitaría nada (lo confirmó una mutación: quitar el
    /// try/catch del Handle seguía dando verde con ese disparador).
    /// </summary>
    [Fact]
    public async Task Un_fallo_inesperado_antes_de_guardar_no_consume_la_operacion_ni_envenena_el_contexto()
    {
        await using var contexto = CrearContexto();
        var operacionId = Guid.NewGuid();
        var plan = new PlanImportacionDto(
            OperacionId: operacionId,
            ClientesCentros: [], Empresas: [], Trabajadores: [],
            Documentos: [new DocumentoImportadoDto(DniSinTrabajadorActivo, NombreTipoDocumento, new DateOnly(2026, 2, 1), YaExiste: false)],
            Asignaciones: [], Advertencias: [], Omitidos: []);

        var intentoFallido = () => ConstruirHandler(contexto, new TrabajadorRepositorioQueFallaAlConsultarPapelera(contexto))
            .Handle(new EjecutarImportacionCommand(plan), CancellationToken.None);
        await intentoFallido.Should().ThrowAsync<InvalidOperationException>(
            "la consulta de DNI en Papelera falla después de registrar la marca de operación");

        // El mismo contexto se reutiliza para un guardado completamente ajeno
        // — exactamente lo que dispara RegistrarHistorialImportacionCommand
        // justo después, en el mismo circuito de Blazor Server.
        contexto.HistorialImportaciones.Add(
            HistorialImportacion.Fallo("Test", "archivo.xlsx", Guid.NewGuid(), "Fallo simulado"));
        await contexto.SaveChangesAsync();

        // Lo que de verdad importa: ese guardado ajeno no puede haber colado
        // la marca de operación como si la importación se hubiera confirmado.
        (await new OperacionImportacionRepository(contexto).ExisteAsync(operacionId)).Should().BeFalse(
            "el fallo ocurrió antes de guardar de verdad — un guardado ajeno no puede darla por confirmada");
    }

    /// <summary>
    /// Issue #2094, B5: los demás tests usan <see cref="SerializacionAltasSinBloqueo"/> y planes sin Asignaciones, así que
    /// no alcanzan la rama serializada. Aquí el plan trae una Asignación y la serialización es la real: la hoja de
    /// Asignaciones, sus acreditaciones y el guardado corren dentro de la transacción con el candado del Tenant tomado.
    /// </summary>
    [Fact]
    public async Task Una_importacion_con_Asignaciones_las_da_de_alta_y_las_acredita_con_el_candado_del_Tenant_tomado()
    {
        const string nombreCentro = "Planta Importación Serializada";
        var (_, canalId, documentoId) = await SembrarCentroConPlataformaAsync(nombreCentro);

        var plan = new PlanImportacionDto(
            OperacionId: Guid.NewGuid(),
            ClientesCentros: [], Empresas: [], Trabajadores: [], Documentos: [],
            Asignaciones: [new AsignacionImportadaDto(Dni, nombreCentro, YaExiste: false)], Advertencias: [], Omitidos: []);

        await using var contexto = CrearContexto();
        var serializacion = new SerializacionQueObservaElCandado(
            new SerializacionAltasAcreditacionEmpresa(contexto, new TransaccionDeComando(contexto), _tenantActual), contexto, ClaveDelCandado);
        var resultado = await ConstruirHandler(contexto, serializacion: serializacion)
            .Handle(new EjecutarImportacionCommand(plan), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.AsignacionesCreadas.Should().Be(1);
        serializacion.Llamadas.Should().Be(1, "un plan con Asignaciones entra por la rama serializada");
        serializacion.CandadosDelTenantAlEntrar.Should().Be(1,
            "la operación serializada empieza con el candado de este Tenant ya concedido en la sesión, no otro candado cualquiera");
        serializacion.CandadosDelTenantAlGuardar.Should().Be(1,
            "la hoja de Asignaciones se guarda con el candado de este Tenant concedido en su transacción");

        await using var verificacion = CrearContexto();
        (await verificacion.AcreditacionesDocumentoPlataforma.CountAsync(a => a.DocumentoId == documentoId && a.CanalGestionDocumentalId == canalId))
            .Should().Be(1, "la Asignación importada acredita el Documento que el Centro exige ante su acceso de plataforma");
    }

    /// <summary>
    /// Issue #2094 (BAJO de Codex en la PR #2101): la lectura de las Asignaciones existentes es una proyección sin rastreo,
    /// así que contar entradas del <c>ChangeTracker</c> no detectaría que alguien la adelantara a antes del candado. Aquí otra
    /// operación confirma la misma Asignación justo antes de que la importación pida el candado del Tenant: solo una lectura
    /// hecha con el candado ya tomado la ve, la cuenta como existente y no da de alta un duplicado.
    /// </summary>
    [Fact]
    public async Task Una_Asignacion_confirmada_por_otra_operacion_antes_del_candado_cuenta_como_existente()
    {
        const string nombreCentro = "Planta Importación Carrera";
        var (centroId, _, _) = await SembrarCentroConPlataformaAsync(nombreCentro);

        var plan = new PlanImportacionDto(
            OperacionId: Guid.NewGuid(),
            ClientesCentros: [], Empresas: [], Trabajadores: [], Documentos: [],
            Asignaciones: [new AsignacionImportadaDto(Dni, nombreCentro, YaExiste: false)], Advertencias: [], Omitidos: []);

        await using var contexto = CrearContexto();
        var serializacion = new SerializacionQueObservaElCandado(
            new SerializacionAltasAcreditacionEmpresa(contexto, new TransaccionDeComando(contexto), _tenantActual), contexto, ClaveDelCandado,
            antesDelCandado: async () =>
            {
                // Otra conexión, confirmada antes de que la importación pida el candado: la carrera que este test fija.
                await using var otraOperacion = CrearContexto();
                otraOperacion.Asignaciones.Add(new CaeManager.Domain.Asignaciones.Asignacion(_trabajadorId, centroId, new DateOnly(2026, 1, 1)));
                await otraOperacion.SaveChangesAsync();
            });
        var resultado = await ConstruirHandler(contexto, serializacion: serializacion)
            .Handle(new EjecutarImportacionCommand(plan), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        serializacion.Llamadas.Should().Be(1, "un plan con Asignaciones entra por la rama serializada");
        resultado.Valor.AsignacionesCreadas.Should().Be(0,
            "la lectura de las Asignaciones existentes corre con el candado tomado y ve la que otra operación acaba de confirmar");
        resultado.Valor.Omitidos.Should().ContainSingle(o => o.Motivo.Contains("ya estaba asignado al centro"),
            "la fila se omite con la causal de la Asignación aparecida entre analizar y confirmar");

        await using var verificacion = CrearContexto();
        (await verificacion.Asignaciones.CountAsync(a => a.TrabajadorId == _trabajadorId && a.CentroId == centroId))
            .Should().Be(1, "la importación no duplica la Asignación que otra operación confirmó mientras esta esperaba");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_asignacion_del_Excel_no_sigue_el_nombre_a_otro_Centro(bool duranteLaEspera)
    {
        const string nombre = "Norte";
        var (id, _, _) = await SembrarCentroConPlataformaAsync(nombre);
        await using var contexto = CrearContexto();
        var norte = await contexto.Centros.AsNoTracking().SingleAsync(c => c.Id == id);
        var sur = new Centro(norte.ClienteId, norte.EmpresaId, "Sur");
        contexto.Centros.Add(sur);
        await contexto.SaveChangesAsync();

        using var libro = new XLWorkbook();
        libro.Worksheets.Add("Centros_Plataformas").Cell(5, 2).Value = nombre;
        var empleados = libro.Worksheets.Add("Empleados");
        (empleados.Cell(4, 1).Value, empleados.Cell(4, 2).Value, empleados.Cell(4, 3).Value, empleados.Cell(4, 4).Value) =
            (1, "Marta", "Ruiz", Dni);
        var hoja = libro.Worksheets.Add("Asignaciones");
        (hoja.Cell(4, 4).Value, hoja.Cell(4, 5).Value) = ("Centro 1", "TOTAL CENTROS");
        (hoja.Cell(5, 1).Value, hoja.Cell(5, 2).Value, hoja.Cell(5, 3).Value, hoja.Cell(5, 4).Value) = (1, "Marta", "Ruiz", "X");
        using var flujo = new MemoryStream();
        libro.SaveAs(flujo);
        flujo.Position = 0;
        var parser = new ClosedXmlImportacionParser(contexto, contexto, contexto, contexto, contexto, contexto,
            Options.Create(new OpcionesPlantillaCaeCompleta
            {
                HojasTrabajadores = [new() { Hoja = "Empleados", RazonSocialEmpresa = "Empresa Concurrencia Importación S.L." }],
            }));
        var plan = await parser.AnalizarAsync(flujo);
        plan.Asignaciones.Should().ContainSingle();

        async Task CambiarNombresAsync()
        {
            await using var otra = CrearContexto();
            (await otra.Centros.SingleAsync(c => c.Id == id)).Actualizar("Este", null, null, null, null);
            await otra.SaveChangesAsync();
            (await otra.Centros.SingleAsync(c => c.Id == sur.Id)).Actualizar(nombre, null, null, null, null);
            await otra.SaveChangesAsync();
        }

        if (!duranteLaEspera) await CambiarNombresAsync();
        var serializacion = new SerializacionQueObservaElCandado(
            new SerializacionAltasAcreditacionEmpresa(contexto, new TransaccionDeComando(contexto), _tenantActual), contexto, ClaveDelCandado,
            antesDelCandado: duranteLaEspera ? CambiarNombresAsync : null);
        var resultado = await ConstruirHandler(contexto, serializacion: serializacion)
            .Handle(new EjecutarImportacionCommand(plan), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.AsignacionesCreadas.Should().Be(0);
        resultado.Valor.Omitidos.Should().Contain(o => o.Hoja == "Asignaciones" && o.Fila == 5 && o.Motivo.Contains("Vuelve a analizar"));
        await using var verificacion = CrearContexto();
        (await verificacion.Asignaciones.AnyAsync(a => a.TrabajadorId == _trabajadorId)).Should().BeFalse();
    }

    /// <summary>Un Centro de otro Cliente empresarial que exige el tipo de Documento, con su acceso de plataforma y un Documento vigente.</summary>
    private async Task<(Guid CentroId, Guid CanalId, Guid DocumentoId)> SembrarCentroConPlataformaAsync(string nombreCentro)
    {
        await using var siembra = CrearContexto();
        var trabajador = await siembra.Trabajadores.SingleAsync(t => t.Id == _trabajadorId);
        var cliente = Empresa.CrearComoCliente("Cliente Importación Serializada S.L.", "B10380194", false, null, null);
        siembra.Empresas.Add(cliente);
        await siembra.SaveChangesAsync();
        var centro = new Centro(cliente.Id, trabajador.EmpresaId!.Value, nombreCentro);
        siembra.Centros.Add(centro);
        await siembra.SaveChangesAsync();
        var proveedor = await siembra.ProveedoresPlataformaCae.FirstAsync();
        var canal = CanalGestionDocumental.DePlataforma(
            centro.Id, "Plataforma", proveedor.Id, "https://plataforma.test", "usuario", "clave");
        var documento = Documento.DeTrabajador(
            _trabajadorId, _tipoDocumentoId, new DateOnly(2026, 2, 1), VigenciaDocumento.VenceEl(new DateOnly(2031, 2, 1)));
        siembra.CanalesGestionDocumental.Add(canal);
        siembra.Documentos.Add(documento);
        siembra.TiposDocumentoCentros.Add(new TipoDocumentoCentro(_tipoDocumentoId, centro.Id));
        await siembra.SaveChangesAsync();
        return (centro.Id, canal.Id, documento.Id);
    }

    /// <summary>La misma clave que <see cref="SerializacionAltasAcreditacionEmpresa"/>: espacio propio más el Tenant.</summary>
    private string ClaveDelCandado => "app.altas_acreditacion_empresa:" + _tenantActual.TenantId;

    /// <summary>
    /// Delega en la serialización real y cuenta, al entrar en la operación y al terminarla, los candados de asesoramiento
    /// concedidos en la sesión cuya clave es la del Tenant. <paramref name="antesDelCandado"/> corre antes de delegar, es
    /// decir, antes de que la serialización real pida el candado.
    /// </summary>
    private sealed class SerializacionQueObservaElCandado(
        ISerializacionAltasAcreditacionEmpresa real, CaeManagerDbContext contexto, string claveDelCandado, Func<Task>? antesDelCandado = null)
        : ISerializacionAltasAcreditacionEmpresa
    {
        /// <summary>
        /// Un candado de asesoramiento con clave bigint aparece en <c>pg_locks</c> partido en <c>classid</c> (32 bits altos)
        /// y <c>objid</c> (32 bits bajos), con <c>objsubid = 1</c>; se recompone para compararlo con la clave esperada.
        /// </summary>
        private const string CandadosDelTenantConcedidosEnEstaSesion =
            "SELECT count(*)::int AS \"Value\" FROM pg_locks WHERE locktype = 'advisory' AND objsubid = 1 " +
            "AND ((classid::bigint << 32) | objid::bigint) = hashtextextended({0}, 0) AND granted AND pid = pg_backend_pid()";

        public int Llamadas { get; private set; }
        public int? CandadosDelTenantAlEntrar { get; private set; }
        public int? CandadosDelTenantAlGuardar { get; private set; }

        public async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            Llamadas++;
            if (antesDelCandado is not null)
                await antesDelCandado();

            return await real.EjecutarAsync(async ct =>
            {
                CandadosDelTenantAlEntrar = await ContarCandadosDelTenantAsync(ct);
                var resultado = await operacion(ct);
                CandadosDelTenantAlGuardar = await ContarCandadosDelTenantAsync(ct);
                return resultado;
            }, cancellationToken);
        }

        private Task<int> ContarCandadosDelTenantAsync(CancellationToken ct) =>
            contexto.Database.SqlQueryRaw<int>(CandadosDelTenantConcedidosEnEstaSesion, claveDelCandado).SingleAsync(ct);
    }

    private static EjecutarImportacionCommandHandler ConstruirHandler(
        CaeManagerDbContext contexto, ITrabajadorRepository? trabajadorRepositorio = null,
        ISerializacionAltasAcreditacionEmpresa? serializacion = null) =>
        new(
            new EmpresaRepository(contexto), trabajadorRepositorio ?? new TrabajadorRepository(contexto), new DocumentoRepository(contexto),
            new AsignacionRepository(contexto), new OperacionImportacionRepository(contexto),
            contexto, contexto, contexto, contexto, contexto, contexto,
            new AutorizacionEscrituraEfectivaFalsa(), AltaAcreditacionesDePrueba.Con(contexto), new AlcanceDatosServiceFalso(),
            serializacion ?? new SerializacionAltasSinBloqueo(), new LimiteEmpresaPropiaSinAplicar(), new ActorAuditoriaFijoFalso());

    private CaeManagerDbContext CrearContexto()
    {
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql =>
            {
                npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                // Fiel a ConfiguracionDeContexto.Aplicar (producción real): un test
                // que no activa reintentos no detectaría una transacción abierta a
                // mano sin envolver en CreateExecutionStrategy() — ver
                // hydra-postgres-retry-strategy-vs-transaccion-explicita. Este
                // handler no abre ninguna a mano, pero el test debe seguir siendo
                // fiel a la configuración real bajo la que corre en producción.
                npgsql.EnableRetryOnFailure(maxRetryCount: 6, maxRetryDelay: TimeSpan.FromSeconds(30), errorCodesToAdd: null);
            })
            .AddInterceptors(new TenantSelladoInterceptor(_tenantActual))
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), _tenantActual);
    }

    private sealed class TrabajadorRepositorioQueFallaAlConsultarPapelera(CaeManagerDbContext contexto)
        : TrabajadorRepository(contexto), ITrabajadorRepository
    {
        public new Task<IReadOnlySet<string>> ObtenerDnisEnPapeleraAsync(
            IReadOnlyCollection<string> dnis, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Fallo simulado tras registrar la marca de operación.");
    }
}
