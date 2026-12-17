using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.FormulariosCentro;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Plantillas;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Lectura inversa X-2 de la demo Inbound (P0a): <c>app_inbound_tec_requerimientos()</c> bajo <c>cae_app_runtime</c> con el
/// contexto firmado. El Tenant TEC lee los requisitos que el Tenant TCE le pide en sus contratos de acceso Activos y
/// vinculados (D10) y dentro de sus fechas el día de negocio (opción C), de las capas del Centro y de las exigencias del
/// Cliente empresarial de su contrato, con la aplicabilidad de cada requisito (<c>SePideA</c>, <c>TiposContratacion</c>) y sin
/// ninguna columna que identifique a un Gestor CAE (P-4, Q-18). Las capas por Actividad y por riesgo, el país, el «No aplica»
/// y el «Modificar» (B-15b) los mide <see cref="RequerimientosTecPorCapasBajoRuntimeTests"/>. Contratos y plantillas comparten Centro y Cliente
/// empresarial, así que lo único que separa un contrato que se lee de uno que no es su estado, sus fechas, su vínculo o la
/// línea Inbound de su Tenant TCE.
/// </summary>
public partial class RequerimientosTecBajoRuntimeTests : IAsyncLifetime
{
    private const string Funcion = "public.app_inbound_tec_requerimientos()";

    private static readonly AtributosRequisito Basicos = new(
        OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, VigenciaMeses: null, ToleranciaDias: null,
        BloqueaAcceso: true, Criterio: "Vigente y firmado", DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
        AmbitoDocumentoRequisito.GeneralTec);

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Logística Delta Sur S.A.");
    private readonly Tenant _tceSinLinea = new("Tenant TCE sin línea Inbound");
    private readonly Tenant _tec = new("Montajes Moncayo S.L.");
    private readonly Tenant _otroTec = new("Otro Tenant TEC de prueba");
    private readonly Guid _usuarioTec = Guid.NewGuid();
    private readonly Guid _usuarioOtroTec = Guid.NewGuid();
    private readonly Guid _usuarioTce = Guid.NewGuid();
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();

    private Guid _activo;
    private Guid _cliente;
    private Guid _centro;
    private Guid _requisitoCentro;
    private Guid _requisitoN3;
    private Guid _tipoCentro;
    private Guid _tipoN3;
    private readonly Dictionary<string, Guid> _excluidos = [];
    private readonly Dictionary<string, Guid> _fueraDeFechas = [];

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tce.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tce, _tceSinLinea, _tec, _otroTec);

            var cliente = Empresa.CrearComoCliente("Cliente empresarial de Delta Sur", "B10380186", false, null, null);
            var otroCliente = Empresa.CrearComoCliente("Otro Cliente empresarial de Delta Sur", "B10380210", false, null, null);
            var contratistaLocal = new Empresa("Montajes Moncayo S.L.", "B10380194");
            contexto.Empresas.AddRange(cliente, otroCliente, contratistaLocal);
            var centro = new Centro(cliente.Id, cliente.Id, "Nave logística de Delta Sur");
            var otroCentro = new Centro(cliente.Id, cliente.Id, "Otro Centro de Delta Sur");
            contexto.Centros.AddRange(centro, otroCentro);
            var tipoCentro = new TipoDocumento("Formación específica del puesto", null, false, 0, AmbitoAplicacion.Trabajador);
            var tipoN3 = new TipoDocumento("Seguro de responsabilidad civil", null, false, 1, AmbitoAplicacion.Empresa);
            var tipoRetirado = new TipoDocumento("Requisito retirado", null, false, 2, AmbitoAplicacion.Trabajador);
            var tipoOtroCentro = new TipoDocumento("Requisito de otro Centro", null, false, 3, AmbitoAplicacion.Trabajador);
            var tipoPlantillaRetirada = new TipoDocumento("Requisito de la plantilla retirada", null, false, 4, AmbitoAplicacion.Trabajador);
            var tipoOtroCliente = new TipoDocumento("Exigencia de otro Cliente empresarial", null, false, 5, AmbitoAplicacion.Empresa);
            contexto.TiposDocumento.AddRange(tipoCentro, tipoN3, tipoRetirado, tipoOtroCentro, tipoPlantillaRetirada, tipoOtroCliente);
            await contexto.SaveChangesAsync();

            // Una plantilla retirada del mismo Centro (convive con la activa: el índice único solo cubre las activas) y las
            // exigencias de otro Cliente empresarial del mismo Tenant TCE: ninguna de las dos es capa del contrato.
            var retirada = PlantillaRequisitos.ParaCentro(centro.Id);
            retirada.AnadirRequisito(tipoPlantillaRetirada, null, Basicos);
            retirada.Retirar();
            var deOtroCliente = PlantillaRequisitos.ParaExigenciasDe(otroCliente.Id);
            deOtroCliente.AnadirRequisito(tipoOtroCliente, null, Basicos with { Origen = OrigenRequisito.ExigenciaN3 });
            contexto.PlantillasRequisitos.AddRange(retirada, deOtroCliente);
            await contexto.SaveChangesAsync();

            var deCentro = PlantillaRequisitos.ParaCentro(centro.Id);
            // Aplicabilidad distinta de la de serie en cada capa, para que las dos columnas no coincidan por casualidad.
            var requisitoCentro = deCentro.AnadirRequisito(tipoCentro, null, Basicos with
            {
                SePideA = DestinatarioRequisito.Extranjeros,
                TiposContratacion = TiposContratacion.CuentaAjena | TiposContratacion.Autonomo,
            });
            var retirado = deCentro.AnadirRequisito(tipoRetirado, null, Basicos);
            deCentro.RetirarRequisito(retirado.Id);
            var deN3 = PlantillaRequisitos.ParaExigenciasDe(cliente.Id);
            var requisitoN3 = deN3.AnadirRequisito(tipoN3, null, Basicos with
            {
                Origen = OrigenRequisito.ExigenciaN3,
                ModoVigencia = ModoVigenciaRequisito.Fija,
                VigenciaMeses = 12,
                BloqueaAcceso = false,
                Criterio = "Póliza en vigor",
                AmbitoDocumento = AmbitoDocumentoRequisito.EspecificoTce,
                SePideA = DestinatarioRequisito.Nacionales,
            });
            var deOtroCentro = PlantillaRequisitos.ParaCentro(otroCentro.Id);
            deOtroCentro.AnadirRequisito(tipoOtroCentro, null, Basicos);
            contexto.PlantillasRequisitos.AddRange(deCentro, deN3, deOtroCentro);

            ContratoAcceso Contrato(bool vincular = true, bool pendiente = false, DateOnly? inicio = null, DateOnly? fin = null)
            {
                var c = ContratoAcceso.Crear(cliente.Id, centro.Id, contratistaLocal.Id, inicio ?? _hoy.AddDays(-10), fin, null,
                    pendienteDeConfirmar: pendiente);
                if (vincular) c.VincularTenantContratista(_tec.Id);
                contexto.ContratosAcceso.Add(c);
                return c;
            }

            _activo = Contrato().Id;
            _excluidos["pendiente de confirmar"] = Contrato(pendiente: true).Id;
            var suspendido = Contrato();
            suspendido.Suspender();
            _excluidos["suspendido"] = suspendido.Id;
            var finalizado = Contrato();
            finalizado.Finalizar(_hoy.AddDays(-1));
            _excluidos["finalizado"] = finalizado.Id;
            var eliminado = Contrato();
            eliminado.MarcarComoEliminado(Guid.NewGuid());
            _excluidos["eliminado"] = eliminado.Id;
            _excluidos["sin vincular"] = Contrato(vincular: false).Id;
            // Activos, vinculados y con las mismas plantillas, pero fuera de sus fechas (opción C). Dos días de margen: el día
            // de negocio de la función sale de now() y el del fixture de DiaDeNegocio.Hoy(), y una medianoche entre los dos no
            // debe meterlos en el resultado.
            _fueraDeFechas["fin ya pasado"] = Contrato(inicio: _hoy.AddDays(-30), fin: _hoy.AddDays(-2)).Id;
            _fueraDeFechas["inicio futuro"] = Contrato(inicio: _hoy.AddDays(2)).Id;
            foreach (var (caso, contrato) in _fueraDeFechas)
                _excluidos[caso] = contrato;

            contexto.ProductosContratados.Add(LineaInbound());
            await contexto.SaveChangesAsync();

            _cliente = cliente.Id;
            _centro = centro.Id;
            _requisitoCentro = requisitoCentro.Id;
            _requisitoN3 = requisitoN3.Id;
            _tipoCentro = tipoCentro.Id;
            _tipoN3 = tipoN3.Id;
        }

        // Un Tenant TCE con plantilla y contrato Activo vinculado al mismo Tenant TEC, pero sin la línea Inbound (DN-7).
        await using (var contexto = Contexto(_tceSinLinea.Id))
        {
            var cliente = Empresa.CrearComoCliente("Cliente empresarial sin línea", "B10380210", false, null, null);
            var contratistaLocal = new Empresa("Montajes Moncayo S.L.", "B10380194");
            contexto.Empresas.AddRange(cliente, contratistaLocal);
            var centro = new Centro(cliente.Id, cliente.Id, "Centro sin línea Inbound");
            contexto.Centros.Add(centro);
            var tipo = new TipoDocumento("Formación del puesto sin línea", null, false, 0, AmbitoAplicacion.Trabajador);
            contexto.TiposDocumento.Add(tipo);
            await contexto.SaveChangesAsync();
            var plantilla = PlantillaRequisitos.ParaCentro(centro.Id);
            plantilla.AnadirRequisito(tipo, null, Basicos);
            contexto.PlantillasRequisitos.Add(plantilla);
            var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratistaLocal.Id, _hoy.AddDays(-10), null, null);
            contrato.VincularTenantContratista(_tec.Id);
            contexto.ContratosAcceso.Add(contrato);
            await contexto.SaveChangesAsync();
            _excluidos["Tenant TCE sin línea"] = contrato.Id;
        }
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Idiomas_de_formulario_solo_para_el_nivel_vigente_del_contrato_y_sin_mezclar_instantaneas()
    {
        await using var origen = Contexto(_tce.Id);
        var tipo = new TipoDocumento("Declaración para Teruel", null, false, 10, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        tipo.EstablecerGrupo(GrupoTipoDocumento.FormacionPrl);
        origen.Add(tipo);
        await origen.SaveChangesAsync();
        var requisitos = await origen.PlantillasRequisitos.Include(p => p.Requisitos)
            .SingleAsync(p => p.CentroId == _centro && p.Activa);
        var nivel = requisitos.AnadirRequisito(tipo, null,
            Basicos with { AmbitoDocumento = AmbitoDocumentoRequisito.EspecificoCentro });
        var plantilla = new PlantillaDocumento(OrigenPlantilla.Externa, "Declaración", AmbitoAplicacion.Trabajador,
            FormatoOrigenPlantilla.PdfVisual, tipo.Id, centroId: _centro, clienteId: _cliente);
        origen.Add(plantilla);
        await origen.SaveChangesAsync();
        var version = new PlantillaDocumentoVersion(plantilla.Id, 1, $"{_tce.Id:N}/original.pdf", new string('a', 64));
        var nombre = new PlantillaElemento(version.Id, TipoElementoPlantilla.Texto, 1, 15, 15, 100, 15, "Nombre",
            FuenteDatoPlantilla.TrabajadorNombreCompleto);
        version.EstablecerElementos([nombre]);
        var ahora = DateTime.UtcNow;
        version.Confirmar(_usuarioTce, ahora);
        origen.Add(version);
        await origen.SaveChangesAsync();
        plantilla.EstablecerVersionActual(version.Id);
        await origen.SaveChangesAsync();
        var es = PublicacionFormularioCentro.Publicar(requisitos, nivel.Id, tipo, plantilla, version,
            "es", [], [nombre.Id], 10, 25, _usuarioTce, ahora);
        var ca = PublicacionFormularioCentro.Publicar(requisitos, nivel.Id, tipo, plantilla, version,
            "ca", [], [], null, null, _usuarioTce, ahora);
        origen.AddRange(es, ca);
        await origen.SaveChangesAsync();

        async Task<IReadOnlyList<FormularioDisponibleTec>> Leer(Guid tenantId, Guid usuario, Guid contrato,
            bool retirar = false)
        {
            await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
            await conexion.OpenAsync();
            var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(conexion,
                n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL")).Options;
            await using var destino = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(),
                new TenantActualAmbiental { TenantId = tenantId });
            var lector = new LectorFormulariosCentroTecEnBase(destino);
            return await lector.EnInstantaneaAsync(async ct =>
            {
                var tx = (NpgsqlTransaction)destino.Database.CurrentTransaction!.GetDbTransaction();
                await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenantId, tenantOrigenId: tenantId,
                    usuarioId: usuario, local: true, transaccion: tx);
                var antes = await lector.DisponiblesAsync(contrato, ct);
                if (retirar)
                {
                    es.Retirar(_usuarioTce, DateTime.UtcNow);
                    await origen.SaveChangesAsync();
                    (await lector.DisponiblesAsync(contrato, ct)).Should().BeEquivalentTo(antes);
                }
                return antes;
            }, default);
        }

        (await Leer(_otroTec.Id, _usuarioOtroTec, _activo)).Should().BeEmpty();
        foreach (var id in _excluidos.Values.Append(Guid.NewGuid()))
            (await Leer(_tec.Id, _usuarioTec, id)).Should().BeEmpty();
        var opciones = await Leer(_tec.Id, _usuarioTec, _activo, retirar: true);
        opciones.Select(o => o.Opcion).Should().BeEquivalentTo(new[]
        {
            new OpcionFormularioCentroTec(es.Id, nivel.Id, "es", true),
            new OpcionFormularioCentroTec(ca.Id, nivel.Id, "ca", false)
        });
        (await Leer(_tec.Id, _usuarioTec, _activo)).Single().Opcion.PublicacionId.Should().Be(ca.Id);
        var versiones = origen.PlantillasDocumentoVersion.Where(v => v.Id == version.Id);
        await versiones.ExecuteUpdateAsync(s => s.SetProperty(v => v.ArchivoOriginalUrl, $"{_otroTec.Id:N}/original.pdf"));
        (await Leer(_tec.Id, _usuarioTec, _activo)).Should().BeEmpty();
        await versiones.ExecuteUpdateAsync(s => s.SetProperty(v => v.ArchivoOriginalUrl, version.ArchivoOriginalUrl));
        (await Leer(_tec.Id, _usuarioTec, _activo)).Should().HaveCount(1);
        requisitos.RetirarRequisito(nivel.Id);
        await origen.SaveChangesAsync();
        (await Leer(_tec.Id, _usuarioTec, _activo)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(TratamientoRequisitosReingreso.Conservar, 1)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar, 1)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar, 1)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar, 2)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar, 2)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar, 3)]
    public async Task El_Tenant_TEC_lee_la_eleccion_de_su_Participacion_y_solo_los_veredictos_aplicables(
        TratamientoRequisitosReingreso tratamiento, int reincorporaciones)
    {
        var ultima = _hoy.ToDateTime(new TimeOnly(8, 0), DateTimeKind.Utc);
        var corte = reincorporaciones == 1 ? ultima : ultima.AddDays(-2);
        var posterior = Guid.NewGuid();
        await using (var contexto = Contexto(_tce.Id))
        {
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _activo);
            var segunda = Empresa.CrearComoContraparte("Segunda Empresa contratista", "B10380228");
            contexto.Empresas.Add(segunda);
            contrato.AnadirParticipacion(segunda.Id, _hoy.AddDays(-6));
            await contexto.SaveChangesAsync();
            async Task VolverAsync(TratamientoRequisitosReingreso eleccion, DateTime instante)
            {
                var alta = DateOnly.FromDateTime(instante);
                contrato.RetirarParticipacion(contrato.EmpresaContratistaId, alta.AddDays(-1), _usuarioTce, instante.AddDays(-1));
                await contexto.SaveChangesAsync();
                contrato.AnadirParticipacion(contrato.EmpresaContratistaId, alta, eleccion, _usuarioTce, instante);
                await contexto.SaveChangesAsync();
            }

            if (reincorporaciones == 3)
                await VolverAsync(TratamientoRequisitosReingreso.Conservar, corte.AddDays(-2));
            await VolverAsync(tratamiento, corte);
            if (reincorporaciones > 1)
                await VolverAsync(TratamientoRequisitosReingreso.Conservar, ultima);

            EvidenciaInbound Evidencia(Guid original, DateTime? subida) => EvidenciaInbound.Registrar(
                new(_activo, _tec.Id, original, Guid.NewGuid()), _tipoN3, new(null, "Montajes Moncayo S.L.", "B10380194"),
                _hoy.AddDays(-3), _hoy.AddMonths(3), false, null,
                new($"{_tce.Id:N}/evidencias/{original:N}.pdf", new string('a', 64)), _usuarioTce, ultima.AddMinutes(2), subida);
            // Las cuatro validaciones son posteriores, incluso la de la versión que estaba en cola antes del reingreso.
            contexto.EvidenciasInbound.AddRange(Evidencia(Guid.NewGuid(), null), Evidencia(Guid.NewGuid(), corte.AddMinutes(-1)),
                Evidencia(Guid.NewGuid(), corte), Evidencia(posterior, corte.AddMinutes(1)));
            await contexto.SaveChangesAsync();
        }

        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tec.Id, tenantOrigenId: _tec.Id, usuarioId: _usuarioTec,
            local: true, transaccion: transaccion);
        await using var lectura = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(conexion).Options, new EphemeralDataProtectionProvider(),
            new TenantActualAmbiental { TenantId = _tec.Id });
        await lectura.Database.UseTransactionAsync(transaccion);
        var requisitos = await new LectorRequerimientosTecEnBase(lectura).RequisitosAsync();
        requisitos.Should().NotBeEmpty().And.OnlyContain(r => r.ContratoAccesoId == _activo
            && r.TratamientoReingreso == tratamiento && r.ReingresoEnUtc == corte);
        var veredictos = await new LectorVeredictosTecEnBase(lectura).VeredictosAsync();
        veredictos.Should().HaveCount(tratamiento == TratamientoRequisitosReingreso.Conservar ? 4 : 1)
            .And.ContainSingle(v => v.DocumentoOrigenId == posterior);
        (await LeerComoRuntimeAsync(_otroTec.Id, _usuarioOtroTec)).Should().BeEmpty();
    }

    [Fact]
    public async Task El_Tenant_TEC_vinculado_lee_las_capas_del_Centro_y_del_Cliente_empresarial_de_su_contrato_activo()
    {
        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);

        filas.Should().HaveCount(2, "un requisito de la plantilla del Centro y otro de las exigencias N3; ni el requisito retirado, ni la plantilla " +
            "retirada, ni la de otro Centro, ni las exigencias de otro Cliente empresarial");
        filas.Should().AllSatisfy(f =>
        {
            f.ContratoAccesoId.Should().Be(_activo);
            f.TenantTceNombre.Should().Be("Logística Delta Sur S.A.");
            f.CentroId.Should().Be(_centro);
            f.CentroNombre.Should().Be("Nave logística de Delta Sur");
            f.ClienteEmpresarialNombre.Should().Be("Cliente empresarial de Delta Sur");
        });

        var centro = filas.Single(f => f.CapaPlantilla == "DeCentro");
        centro.Should().BeEquivalentTo(new
        {
            RequisitoId = _requisitoCentro,
            TipoDocumentoId = _tipoCentro,
            TipoDocumentoNombre = "Formación específica del puesto",
            Entidad = "Trabajador",
            Criterio = "Vigente y firmado",
            ModoVigencia = "LaPoneElDocumento",
            VigenciaMeses = (int?)null,
            ToleranciaDias = (int?)null,
            BloqueaAcceso = true,
            AmbitoDocumento = "GeneralTec",
            SePideA = "Extranjeros",
            TiposContratacion = (int)(TiposContratacion.CuentaAjena | TiposContratacion.Autonomo),
        });
        var n3 = filas.Single(f => f.CapaPlantilla == "ExigenciasClienteEmpresarial");
        n3.Should().BeEquivalentTo(new
        {
            RequisitoId = _requisitoN3,
            TipoDocumentoId = _tipoN3,
            TipoDocumentoNombre = "Seguro de responsabilidad civil",
            Entidad = "Empresa",
            Criterio = "Póliza en vigor",
            ModoVigencia = "Fija",
            VigenciaMeses = (int?)12,
            BloqueaAcceso = false,
            AmbitoDocumento = "EspecificoTce",
            SePideA = "Nacionales",
            TiposContratacion = (int)TiposContratacion.Todos,
        });
    }

    [Fact]
    public async Task Un_contrato_Activo_fuera_de_sus_fechas_no_da_filas()
    {
        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);
        (string, bool, bool, Guid?) activoVinculadoSinCierreNiBaja = ("Activo", false, false, _tec.Id);

        filas.Select(f => f.ContratoAccesoId).Distinct().Should().Equal([_activo], "control: el contrato dentro de sus fechas sí se lee");
        foreach (var (caso, contrato) in _fueraDeFechas)
        {
            filas.Where(f => f.ContratoAccesoId == contrato).Should().BeEmpty(caso);
            // Control: lo único que lo separa del contrato leído son las fechas, no el estado, el cierre, la baja ni el vínculo.
            (await EstadoDelContratoAsync(contrato)).Should().Be(activoVinculadoSinCierreNiBaja, caso);
        }
    }

    [Fact]
    public async Task El_dia_de_inicio_y_el_de_fin_del_contrato_cuentan_como_vigentes()
    {
        // Las dos fechas en el día de negocio que calcula PostgreSQL, para que la frontera la marque el mismo reloj que la función.
        await using (var conexion = new NpgsqlConnection(_cadena))
        {
            await conexion.OpenAsync();
            await using var comando = new NpgsqlCommand(
                """
                UPDATE public."ContratosAcceso"
                   SET "FechaInicio" = (now() AT TIME ZONE 'Europe/Madrid')::date,
                       "FechaFin" = (now() AT TIME ZONE 'Europe/Madrid')::date
                 WHERE "Id" = @id;
                """, conexion);
            comando.Parameters.AddWithValue("id", _activo);
            (await comando.ExecuteNonQueryAsync()).Should().Be(1);
        }

        (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Select(f => f.ContratoAccesoId).Distinct().Should().Equal(
            [_activo], "VigenteEn incluye el día de inicio y el de fin");
    }

    private async Task<Guid> CrearTrabajadoraAsignadaAsync()
    {
        await using var contexto = Contexto(_tec.Id);
        var propia = new Empresa("Montajes Moncayo S.L.", "B10380194");
        contexto.Empresas.Add(propia);
        await contexto.SaveChangesAsync();
        var pilar = Trabajador.DeEmpresa(propia.Id, "Pilar", "Sanz Gil", "11111111H");
        contexto.Trabajadores.Add(pilar);
        contexto.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
            _tce.Id, _activo, _centro, pilar.Id, _usuarioTec, DateTime.UtcNow));
        await contexto.SaveChangesAsync();
        return pilar.Id;
    }

    [Fact]
    public async Task Un_No_aplica_eliminado_no_oculta_el_requisito_ni_para_todos_ni_para_un_Trabajador()
    {
        var trabajador = await CrearTrabajadoraAsignadaAsync();

        // Los dos «No aplica» del requisito del Centro (de Trabajador y no N1), vigentes y eliminados. Dos días de margen: el
        // día de la función sale de now().
        Guid paraTodos, paraElTrabajador;
        await using (var contexto = Contexto(_tce.Id))
        {
            var respaldo = Documento.DeEmpresa(_cliente, _tipoN3, _hoy, VigenciaDocumento.NoCaduca, "respaldo.pdf");
            contexto.Documentos.Add(respaldo);
            await contexto.SaveChangesAsync();
            var requisito = await contexto.RequisitosPlantilla.SingleAsync(r => r.Id == _requisitoCentro);
            ExcepcionRequisito NoAplicaEliminado(Guid? sujeto)
            {
                var excepcion = ExcepcionRequisito.Marcar(_activo, requisito, sujeto, "Visita sin trabajos", "Ana Ruiz",
                    "Directora de PRL", respaldo.Id, _usuarioTce, _hoy.AddDays(-2), null, _hoy.AddDays(-2));
                excepcion.MarcarComoEliminado(_usuarioTce);
                return excepcion;
            }

            var todos = NoAplicaEliminado(null);
            var delTrabajador = NoAplicaEliminado(trabajador);
            contexto.ExcepcionesRequisito.AddRange(todos, delTrabajador);
            await contexto.SaveChangesAsync();
            (paraTodos, paraElTrabajador) = (todos.Id, delTrabajador.Id);
        }

        async Task<Fila?> RequisitoDelCentro() =>
            (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).SingleOrDefault(f => f.RequisitoId == _requisitoCentro);

        var fila = await RequisitoDelCentro();
        fila.Should().NotBeNull("un «No aplica» para todos eliminado no quita la fila");
        fila!.NoAplicaSujetoIds.Should().BeEmpty("un «No aplica» de un Trabajador eliminado no se le aplica");

        // Control: lo único que los dejaba fuera era la baja. Se restauran con la identidad propietaria, uno a uno.
        async Task Restaurar(Guid excepcion)
        {
            await using var conexion = new NpgsqlConnection(_cadena);
            await conexion.OpenAsync();
            await using var comando = new NpgsqlCommand(
                """UPDATE public."ExcepcionesRequisito" SET "EstaEliminado" = false WHERE "Id" = @id;""", conexion);
            comando.Parameters.AddWithValue("id", excepcion);
            (await comando.ExecuteNonQueryAsync()).Should().Be(1);
        }

        await Restaurar(paraElTrabajador);
        (await RequisitoDelCentro())!.NoAplicaSujetoIds.Should().Equal([trabajador], "control: sin la baja, el Trabajador lo tiene");
        await Restaurar(paraTodos);
        (await RequisitoDelCentro()).Should().BeNull("control: sin la baja, el «No aplica» para todos quita la fila");
    }

    /// <summary>
    /// Defensa en profundidad (AnadeLecturaPerfilesDelContratoInbound, ampliación por auditoría): la función ya no devuelve el id
    /// de un Trabajador anonimizado o dado de baja lógica en el «No aplica» de un Trabajador. Hasta ahora solo lo descartaba
    /// <c>ObtenerRequerimientosTecQuery</c>.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_No_aplica_de_un_Trabajador_anonimizado_o_dado_de_baja_no_devuelve_su_id(bool anonimizar)
    {
        var trabajador = await CrearTrabajadoraAsignadaAsync();

        await using (var contexto = Contexto(_tce.Id))
        {
            var respaldo = Documento.DeEmpresa(_cliente, _tipoN3, _hoy, VigenciaDocumento.NoCaduca, "respaldo.pdf");
            contexto.Documentos.Add(respaldo);
            await contexto.SaveChangesAsync();
            var requisito = await contexto.RequisitosPlantilla.SingleAsync(r => r.Id == _requisitoCentro);
            contexto.ExcepcionesRequisito.Add(ExcepcionRequisito.Marcar(_activo, requisito, trabajador, "Visita sin trabajos", "Ana Ruiz",
                "Directora de PRL", respaldo.Id, _usuarioTce, _hoy.AddDays(-2), null, _hoy.AddDays(-2)));
            await contexto.SaveChangesAsync();
        }

        async Task<Fila?> RequisitoDelCentro() =>
            (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).SingleOrDefault(f => f.RequisitoId == _requisitoCentro);

        (await RequisitoDelCentro())!.NoAplicaSujetoIds.Should().Equal([trabajador], "control: en activo, el Trabajador tiene su «No aplica»");

        await using (var contexto = Contexto(_tec.Id))
        {
            var pilar = await contexto.Trabajadores.SingleAsync(t => t.Id == trabajador);
            if (anonimizar)
                pilar.Anonimizar(DateTime.UtcNow);
            else
                pilar.MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
        }

        (await RequisitoDelCentro())!.NoAplicaSujetoIds.Should().BeEmpty(
            anonimizar ? "un Trabajador anonimizado no sale de la función" : "un Trabajador dado de baja no sale de la función");
    }

    [Fact]
    public Task La_lectura_sigue_a_la_participacion_del_Tenant_TEC_y_no_a_la_columna_del_contrato() =>
        ComprobarParticipacionAsync(async (tenant, usuario) =>
            (await LeerComoRuntimeAsync(tenant, usuario)).Select(f => f.ContratoAccesoId).Distinct().ToList(),
            incluyeFuturas: false);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public Task Contratos_vinculados_incluye_la_Participacion_futura_y_la_oculta_desde_la_retirada_sin_duplicar_el_contrato(
        int diasHastaRetirada) =>
        ComprobarParticipacionAsync(async (tenant, usuario) =>
        {
            await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
            await conexion.OpenAsync();
            await using var transaccion = await conexion.BeginTransactionAsync();
            await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, tenantOrigenId: tenant, usuarioId: usuario,
                local: true, transaccion: transaccion);
            await using (var identidad = new NpgsqlCommand("SELECT session_user::text || '/' || current_user::text;", conexion, transaccion))
                ((string)(await identidad.ExecuteScalarAsync())!).Should().Be("cae_app_runtime/cae_app_runtime");

            // La lista también incluye otros estados del contrato. Contar todas las filas del contrato en prueba, sin DISTINCT.
            await using var comando = new NpgsqlCommand(
                """SELECT "ContratoAccesoId" FROM public.app_inbound_tec_contratos_vinculados() WHERE "ContratoAccesoId" = @contrato""",
                conexion, transaccion);
            comando.Parameters.AddWithValue("contrato", _activo);
            await using var lector = await comando.ExecuteReaderAsync();
            var ids = new List<Guid>();
            while (await lector.ReadAsync())
                ids.Add(lector.GetGuid(0));
            return ids;
        }, incluyeFuturas: true, diasHastaRetirada: diasHastaRetirada);

    private async Task ComprobarParticipacionAsync(Func<Guid, Guid, Task<List<Guid>>> leer, bool incluyeFuturas, int diasHastaRetirada = 0)
    {
        // IN-44, parte 2b3 (D3). El contrato no cambia en toda la prueba: Activo, en fechas y con su columna
        // "TenantContratistaId" en el Tenant TEC. Lo que cambia es la participación, con la identidad propietaria y con el
        // día de negocio que calcula PostgreSQL, el mismo reloj de la función.
        const string hoy = "(now() AT TIME ZONE 'Europe/Madrid')::date";
        var usuario = Guid.NewGuid();
        async Task Participaciones(string sql)
        {
            await using var conexion = new NpgsqlConnection(_cadena);
            await conexion.OpenAsync();
            await using var comando = new NpgsqlCommand(sql, conexion);
            comando.Parameters.AddWithValue("contrato", _activo);
            if (sql.Contains("@usuario", StringComparison.Ordinal))
                comando.Parameters.AddWithValue("usuario", usuario);
            if (sql.Contains("@dias", StringComparison.Ordinal))
                comando.Parameters.AddWithValue("dias", diasHastaRetirada);
            (await comando.ExecuteNonQueryAsync()).Should().Be(1, sql);
        }

        Task<List<Guid>> Contratos() => leer(_tec.Id, _usuarioTec);

        (await Contratos()).Should().Equal([_activo], "control: con la participación del alta, Activa y empezada, se lee");

        await Participaciones($"""UPDATE public."ParticipacionesContratoAcceso" SET "FechaAlta" = {hoy} + 1 WHERE "ContratoAccesoId" = @contrato""");
        if (incluyeFuturas)
            (await Contratos()).Should().Equal([_activo], "el Tenant TEC ya puede preparar el contrato");
        else
            (await Contratos()).Should().BeEmpty("una Participación futura aún no da lectura documental al Tenant TEC");

        await Participaciones(
            """
            UPDATE public."ParticipacionesContratoAcceso"
               SET "Estado" = 'Anulada', "RetiradaPorUsuarioId" = @usuario, "RetiradaEnUtc" = now()
             WHERE "ContratoAccesoId" = @contrato
            """);
        // Llegado su día de alta, sigue fuera: la deja fuera el estado, no la fecha (el disparador solo protege la salida).
        await Participaciones($"""UPDATE public."ParticipacionesContratoAcceso" SET "FechaAlta" = {hoy} - 1 WHERE "ContratoAccesoId" = @contrato""");
        (await Contratos()).Should().BeEmpty("una participación Anulada nunca da lectura, tampoco con el alta ya pasada");

        // La Empresa contratista vuelve con una participación nueva: nace con el Tenant TEC del contrato (disparador de la parte 2b1).
        Task NuevaParticipacionActiva() => Participaciones(
            $"""
            INSERT INTO public."ParticipacionesContratoAcceso"
                ("Id", "ContratoAccesoId", "ClienteEmpresarialId", "EmpresaContratistaId", "Estado", "FechaAlta", "TenantId",
                 "Version", "CreadoEnUtc", "EstaEliminado")
            SELECT gen_random_uuid(), "ContratoAccesoId", "ClienteEmpresarialId", "EmpresaContratistaId", 'Activa', {hoy}, "TenantId",
                   gen_random_uuid(), now(), false
              FROM public."ParticipacionesContratoAcceso" WHERE "ContratoAccesoId" = @contrato AND "Estado" = 'Anulada'
            """);
        await NuevaParticipacionActiva();
        (await Contratos()).Should().Equal([_activo], "la participación nueva, Activa desde hoy, vuelve a dar lectura");
        (await leer(_otroTec.Id, _usuarioOtroTec)).Should().BeEmpty("y solo a su Tenant TEC");

        await Participaciones(
            $"""
            UPDATE public."ParticipacionesContratoAcceso"
               SET "Estado" = 'Retirada', "FechaRetirada" = {hoy} + @dias, "RetiradaPorUsuarioId" = @usuario, "RetiradaEnUtc" = now()
             WHERE "ContratoAccesoId" = @contrato AND "Estado" = 'Activa'
            """);
        if (diasHastaRetirada == 0)
            (await Contratos()).Should().BeEmpty("el día de su retirada la Participación deja de contar");
        else
        {
            (await Contratos()).Should().Equal([_activo], "una retirada con efecto mañana aún permite ver el contrato");
            await NuevaParticipacionActiva();
            (await Contratos()).Should().Equal([_activo],
                "la Participación Retirada con efecto mañana y la Activa desde hoy dan una sola fila del contrato");
        }

        (await EstadoDelContratoAsync(_activo)).Should().Be(("Activo", false, false, (Guid?)_tec.Id),
            "control: el contrato sigue Activo, sin cierre, sin baja y con su columna en el Tenant TEC; lo decide la participación");
    }

    [Fact]
    public async Task Un_contrato_que_no_esta_Activo_o_un_Tenant_TCE_sin_linea_Inbound_no_da_filas()
    {
        var contratos = (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Select(f => f.ContratoAccesoId).Distinct().ToList();

        contratos.Should().Equal([_activo], "control: el contrato Activo, con las mismas plantillas, sí se lee");
        foreach (var (caso, contrato) in _excluidos)
            contratos.Should().NotContain(contrato, caso);
        (await RequisitosActivosDelTenantAsync(_tceSinLinea.Id)).Should().BePositive(
            "control: el Tenant TCE sin línea tiene requisitos, y lo que los quita es el gate DN-7");
    }

    [Fact]
    public async Task Otro_Tenant_TEC_no_ve_nada_aunque_la_GUC_diga_el_Tenant_TEC_vinculado()
    {
        (await LeerComoRuntimeAsync(_otroTec.Id, _usuarioOtroTec)).Should().BeEmpty();

        // La conexión puede escribir app.tenant_id, pero no firmar el contexto: el Tenant TEC sale del token.
        (await LeerComoRuntimeAsync(_otroTec.Id, _usuarioOtroTec, $"SET LOCAL app.tenant_id = '{_tec.Id}';")).Should().BeEmpty();
        (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Should().NotBeEmpty("control: con su propio token, el Tenant TEC sí lee");
    }

    [Fact]
    public async Task Bajo_un_Operador_CAE_externo_solo_cuenta_el_Tenant_activo_y_nunca_el_de_origen()
    {
        // Una persona cuyo Tenant de origen es el Tenant TEC vinculado, operando otro Tenant beneficiario: no lee lo del suyo.
        (await LeerComoRuntimeAsync(_otroTec.Id, _usuarioTec, tenantOrigen: _tec.Id)).Should().BeEmpty(
            "el Tenant TEC es el activo del contexto, no el de origen de la persona (operación ≠ propiedad)");
        // Y al revés: operando el Tenant TEC vinculado desde otro Tenant de origen, lee lo del Tenant TEC activo.
        (await LeerComoRuntimeAsync(_tec.Id, _usuarioOtroTec, tenantOrigen: _otroTec.Id)).Select(f => f.ContratoAccesoId)
            .Distinct().Should().Equal([_activo]);
    }

    [Fact]
    public async Task Sin_contexto_firmado_o_sin_usuario_lanza_42501()
    {
        foreach (var firmar in new Func<NpgsqlConnection, NpgsqlTransaction, Task>[]
                 {
                     (_, _) => Task.CompletedTask,
                     (conexion, transaccion) => ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tec.Id, local: true, transaccion: transaccion),
                 })
        {
            await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
            await conexion.OpenAsync();
            await using var transaccion = await conexion.BeginTransactionAsync();
            await firmar(conexion, transaccion);
            await using var comando = new NpgsqlCommand($"SELECT * FROM {Funcion};", conexion, transaccion);

            var excepcion = await Assert.ThrowsAsync<PostgresException>(() => comando.ExecuteNonQueryAsync());

            excepcion.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "«sin contexto» no es «sin requisitos»");
        }
    }

    [Fact]
    public async Task Ninguna_columna_del_resultado_identifica_a_un_Gestor_CAE()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            $"""
            SELECT a.nombre
              FROM pg_proc p, unnest(p.proargnames, p.proargmodes) WITH ORDINALITY AS a(nombre, modo, orden)
             WHERE p.oid = '{Funcion}'::regprocedure AND a.modo = 't'
             ORDER BY a.orden;
            """, conexion);
        var columnas = new List<string>();
        await using (var lector = await comando.ExecuteReaderAsync())
        {
            while (await lector.ReadAsync())
                columnas.Add(lector.GetString(0));
        }

        columnas.Should().Equal(
            "ContratoAccesoId", "TenantTceNombre", "CentroId", "CentroNombre", "ClienteEmpresarialNombre", "RequisitoId",
            "TipoDocumentoId", "TipoDocumentoNombre", "Entidad", "Criterio", "ModoVigencia", "VigenciaMeses", "ToleranciaDias",
            "BloqueaAcceso", "AmbitoDocumento", "CapaPlantilla", "SePideA", "TiposContratacion", "ModoVigenciaAdicional",
            "VigenciaMesesAdicional", "NoAplicaSujetoIds", "TiposEquivalentesNombres", "TratamientoReingreso", "ReingresoEnUtc");
        columnas.Should().NotContain(c => c.Contains("Usuario", StringComparison.OrdinalIgnoreCase)
                                          || c.Contains("Gestor", StringComparison.OrdinalIgnoreCase)
                                          || c.Contains("Email", StringComparison.OrdinalIgnoreCase)
                                          || c.Contains("Correo", StringComparison.OrdinalIgnoreCase)
                                          || c.Contains("Ejecutivo", StringComparison.OrdinalIgnoreCase),
            "P-4 y Q-18: ni usuario, ni nombre, ni correo de un Gestor CAE");
    }

    [Fact]
    public async Task Es_SECURITY_DEFINER_con_search_path_fijo_y_solo_la_ejecuta_el_runtime()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand($"""
            SELECT p.prosecdef, p.proconfig, p.provolatile::text, p.pronargs,
                   p.proowner = (SELECT c.relowner FROM pg_class c WHERE c.oid = 'public."ContratosAcceso"'::regclass),
                   COALESCE((SELECT bool_or(a.grantee = 0) FROM aclexplode(p.proacl) a), true),
                   has_function_privilege('cae_app_runtime', p.oid, 'EXECUTE'),
                   has_function_privilege('cae_app_soporte', p.oid, 'EXECUTE'),
                   has_function_privilege('cae_app_aprovisionamiento', p.oid, 'EXECUTE')
            FROM pg_proc p WHERE p.oid = '{Funcion}'::regprocedure;
            """, conexion);

        await using var lector = await comando.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();
        lector.GetBoolean(0).Should().BeTrue("sin SECURITY DEFINER no leería nada del Tenant TCE");
        lector.GetFieldValue<string[]>(1).Should().Equal(["search_path=pg_catalog, pg_temp"]);
        lector.GetString(2).Should().Be("v", "compara el inicio de la línea con clock_timestamp(), como el gate DN-7");
        lector.GetInt16(3).Should().Be(0, "ningún parámetro elige el Tenant TEC");
        lector.GetBoolean(4).Should().BeTrue("lee con el propietario de las tablas");
        lector.GetBoolean(5).Should().BeFalse("PUBLIC no la ejecuta");
        lector.GetBoolean(6).Should().BeTrue();
        lector.GetBoolean(7).Should().BeFalse("Soporte TALVEG no lee los requerimientos de un Tenant TEC");
        lector.GetBoolean(8).Should().BeFalse();
    }

    private sealed record Fila(
        Guid ContratoAccesoId, string TenantTceNombre, Guid CentroId, string CentroNombre, string ClienteEmpresarialNombre,
        Guid RequisitoId, Guid TipoDocumentoId, string TipoDocumentoNombre, string Entidad, string? Criterio, string ModoVigencia,
        int? VigenciaMeses, int? ToleranciaDias, bool BloqueaAcceso, string AmbitoDocumento, string CapaPlantilla, string SePideA,
        int TiposContratacion, Guid[] NoAplicaSujetoIds);

    private async Task<List<Fila>> LeerComoRuntimeAsync(Guid tenant, Guid usuario, string? antes = null, Guid? tenantOrigen = null)
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, tenantOrigenId: tenantOrigen ?? tenant, usuarioId: usuario,
            local: true, transaccion: transaccion);

        await using (var identidad = new NpgsqlCommand("SELECT session_user::text || '/' || current_user::text;", conexion, transaccion))
            ((string)(await identidad.ExecuteScalarAsync())!).Should().Be("cae_app_runtime/cae_app_runtime");
        if (antes is not null)
        {
            await using var previo = new NpgsqlCommand(antes, conexion, transaccion);
            await previo.ExecuteNonQueryAsync();
        }

        await using var comando = new NpgsqlCommand($"SELECT * FROM {Funcion};", conexion, transaccion);
        var filas = new List<Fila>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
        {
            filas.Add(new Fila(
                lector.GetGuid(0), lector.GetString(1), lector.GetGuid(2), lector.GetString(3), lector.GetString(4),
                lector.GetGuid(5), lector.GetGuid(6), lector.GetString(7), lector.GetString(8),
                lector.IsDBNull(9) ? null : lector.GetString(9), lector.GetString(10),
                lector.IsDBNull(11) ? null : lector.GetInt32(11), lector.IsDBNull(12) ? null : lector.GetInt32(12),
                lector.GetBoolean(13), lector.GetString(14), lector.GetString(15), lector.GetString(16), lector.GetInt32(17),
                lector.GetFieldValue<Guid[]>(20)));
        }

        return filas;
    }

    private async Task<(string Estado, bool Cerrado, bool Eliminado, Guid? TenantContratista)> EstadoDelContratoAsync(Guid contrato)
    {
        // Identidad propietaria: ve las filas sin la RLS.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """
            SELECT "Estado", "FechaCierreReal" IS NOT NULL, "EstaEliminado", "TenantContratistaId"
              FROM public."ContratosAcceso" WHERE "Id" = @id;
            """, conexion);
        comando.Parameters.AddWithValue("id", contrato);
        await using var lector = await comando.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();
        return (lector.GetString(0), lector.GetBoolean(1), lector.GetBoolean(2), lector.IsDBNull(3) ? null : lector.GetGuid(3));
    }

    private async Task<long> RequisitosActivosDelTenantAsync(Guid tenant)
    {
        // Identidad propietaria: ve las filas sin la RLS.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """SELECT count(*) FROM public."RequisitosPlantilla" WHERE "TenantId" = @tenant AND "Activo";""", conexion);
        comando.Parameters.AddWithValue("tenant", tenant);
        return (long)(await comando.ExecuteScalarAsync())!;
    }

    private static ProductoContratado LineaInbound() => ProductoContratado.Contratar(LineaProductoContratado.Inbound,
        "cus_PagadorDeltaSur", TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow);

    private CaeManagerDbContext Contexto(Guid tenantId)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadena, n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenant))
            .Options;
        return new(opciones, new EphemeralDataProtectionProvider(), tenant);
    }
}
