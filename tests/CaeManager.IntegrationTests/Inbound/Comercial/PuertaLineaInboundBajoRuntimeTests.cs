using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Empresas.Commands.EliminarEmpresa;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.CentrosPropios;
using CaeManager.Application.Inbound.Comercial;
using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CrearContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.CentrosInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Riesgos;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.IntegrationTests.Operaciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Comercial;

/// <summary>
/// La puerta de línea Inbound (<see cref="PuertaLineaInboundBehavior{TRequest,TResponse}"/>, ADR-013 N-5, R2-02) de punta a
/// punta: un <see cref="IComandoInbound"/> enviado por el <see cref="ISender"/> del contenedor de producción
/// (AddApplication + AddInfrastructure), con el Tenant TCE como Tenant activo, contra PostgreSQL real y como
/// <c>cae_app_runtime</c> con contexto firmado. La puerta lee <c>ProductosContratados</c> bajo la RLS de la petición.
/// Los tests de Application prueban la regla con dobles; aquí se prueba que la puerta está en el pipeline real y que su
/// lectura funciona bajo RLS.
///
/// <para>
/// Se prueban <see cref="CambiarInterruptorCadenaInboundCommand"/> y <see cref="CrearContratoAccesoCommand"/> con sus
/// handlers reales. El control positivo de cada comando demuestra que la escritura llega a la base cuando la puerta abre.
/// </para>
///
/// <para>
/// Mutación que detecta el cambio de interruptor: quitar el registro de <see cref="PuertaLineaInboundBehavior{TRequest,TResponse}"/> en
/// <c>ApplicationServiceCollectionExtensions.AddApplication</c>. Sin la puerta, el comando llega al handler, cuya
/// comprobación propia de la línea lo deniega con <c>ConfiguracionInbound.SinLineaInbound</c>: los tres rechazos fallan en la
/// aserción del código <c>Autorizacion.ComandoInboundSinLineaInbound</c>. La aserción de que no se persiste nada no es la
/// que detecta esa mutación (el handler tampoco guarda); fija el efecto que la puerta tiene que garantizar.
/// </para>
/// </summary>
public partial class PuertaLineaInboundBajoRuntimeTests : IAsyncLifetime
{
    // Fechas relativas al reloj real: la puerta lee con TimeProvider.System y exige que el inicio ya haya llegado.
    private static readonly DateTime Desde = DateTime.UtcNow.AddDays(-10);

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Tenant TCE de prueba");
    private readonly Tenant _otro = new("Otro Tenant TCE de prueba");
    private readonly Guid _administrador = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await BaseDatosPostgresDePruebas.MigrarAsync(_cadena);
        await using var contexto = ContextoDeSiembra(_tce.Id);
        contexto.Tenants.AddRange(_tce, _otro);
        await contexto.SaveChangesAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Sin_linea_Inbound_el_comando_se_deniega_en_la_puerta_y_no_se_persiste_nada()
    {
        var resultado = await EnviarComoAdministradorAsync(_tce.Id, beneficiariosVisibles: []);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ErroresPuertaLineaInbound.SinLineaInbound.Codigo,
            "la puerta del pipeline deniega antes del handler, con su propio código");
        (await ContarFilasAsync()).Should().Be((0, 0));
    }

    [Fact]
    public async Task Con_la_linea_Inbound_vigente_el_comando_pasa_y_se_guarda()
    {
        await SembrarLineaAsync(_tce.Id, dadaDeBaja: false);

        var resultado = await EnviarComoAdministradorAsync(_tce.Id, beneficiariosVisibles: [_tce.Id]);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? $"código: {resultado.Error.Codigo}" : string.Empty);
        (await ContarFilasAsync(_tce.Id)).Should().Be((1, 1),
            "control del instrumento: con la puerta abierta, la escritura del handler llega a la base bajo RLS");
    }

    [Fact]
    public async Task La_linea_Inbound_vigente_y_el_rol_de_sesion_sin_cuenta_en_el_Tenant_propietario_no_bastan()
    {
        await SembrarLineaAsync(_tce.Id, dadaDeBaja: false);

        var resultado = await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id],
            new CambiarInterruptorCadenaInboundCommand(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, VersionEsperada: 0));

        resultado.Error.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo);
        (await ContarFilasAsync()).Should().Be((0, 0));
    }

    [Fact]
    public async Task Con_la_linea_Inbound_dada_de_baja_el_comando_se_deniega()
    {
        await SembrarLineaAsync(_tce.Id, dadaDeBaja: true);

        var resultado = await EnviarComoAdministradorAsync(_tce.Id, beneficiariosVisibles: [_tce.Id]);

        resultado.Error.Codigo.Should().Be(ErroresPuertaLineaInbound.SinLineaInbound.Codigo);
        (await ContarFilasAsync()).Should().Be((0, 0));
    }

    [Fact]
    public async Task La_linea_Inbound_vigente_de_otro_Tenant_no_habilita()
    {
        await SembrarLineaAsync(_otro.Id, dadaDeBaja: false);

        var resultado = await EnviarComoAdministradorAsync(_tce.Id, beneficiariosVisibles: []);

        resultado.Error.Codigo.Should().Be(ErroresPuertaLineaInbound.SinLineaInbound.Codigo,
            "la línea de otro Tenant no la ve la RLS ni la consulta, que filtra por el Tenant activo");
        (await ContarFilasAsync()).Should().Be((0, 0));
    }

    /// <summary>
    /// El recorrido de una organización nueva, sin ningún Cliente empresarial: solo su Empresa propia, como la deja el alta del
    /// Tenant (issue 748). Cada paso va por el pipeline real y bajo RLS, también la lectura del selector de Centros.
    /// </summary>
    [Fact]
    public async Task Una_organizacion_solo_con_su_Empresa_propia_crea_su_primer_Centro_y_lo_usa_en_un_contrato_de_acceso()
    {
        var propia = new Empresa("Bodegas del Ebro S.L.", "B10380202");
        var contratista = Empresa.CrearComoContraparte("Montajes Moncayo S.L.", "B10380194");
        await using (var contexto = ContextoDeSiembra(_tce.Id))
        {
            contexto.Empresas.AddRange(propia, contratista);
            await contexto.SaveChangesAsync();
        }
        await using (var contexto = ContextoDeSiembra(_otro.Id))
        {
            contexto.Empresas.Add(new Empresa("Talleres de otra organización S.L.", "B10380186"));
            await contexto.SaveChangesAsync();
        }
        await SembrarLineaAsync(_tce.Id, dadaDeBaja: false, declaraSoloInbound: true);
        await SembrarLineaAsync(_otro.Id, dadaDeBaja: false, declaraSoloInbound: true);

        var alta = await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], new CrearCentroPropioCommand("Nave norte", null, null, null));
        alta.EsExitoso.Should().BeTrue(alta.EsFallido ? $"código: {alta.Error.Codigo}" : string.Empty);
        await using (var lectura = ContextoDeSiembra(_tce.Id))
        {
            var centro = await lectura.Centros.IgnoreQueryFilters().SingleAsync();
            (centro.Id, centro.TenantId, centro.ClienteId, centro.EmpresaId).Should().Be((alta.Valor, _tce.Id, propia.Id, propia.Id));
        }

        var elegible = (await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], new ObtenerCentrosParaAltaContratoAccesoQuery()))
            .Should().ContainSingle().Subject;
        (elegible.Id, elegible.ClienteEmpresarialId).Should().Be((alta.Valor, propia.Id));
        var contrato = await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], new CrearContratoAccesoCommand(
            elegible.ClienteEmpresarialId, elegible.Id, contratista.Id, DiaDeNegocio.Hoy(), null, null,
            ContactoNombre: "Ana Pérez", ContactoCorreo: "ana@example.com"));
        contrato.EsExitoso.Should().BeTrue(contrato.EsFallido ? $"código: {contrato.Error.Codigo}" : string.Empty);

        var ajena = await EnviarComoAdministradorAsync(_otro.Id, [_otro.Id], new ObtenerCentrosPropiosQuery());
        ajena.PuedeCrear.Should().BeTrue();
        ajena.Centros.Should().BeEmpty("el Centro es de otro Tenant");

        // Cumplimiento, credenciales y bitácora conservan el contrato aunque su Cliente empresarial sea la Empresa propia.
        var entradaId = await SembrarEntradaAsync(contrato.Valor, elegible.Id, contratista.Id);

        var informe = await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], new ObtenerInformeCumplimientoInboundQuery());
        var fila = informe!.Centros.Should().ContainSingle().Subject;
        (fila.CentroId, fila.Centro).Should().Be((elegible.Id, "Nave norte"));
        fila.EmpresasContratistas.Should().ContainSingle().Which.EmpresaContratistaId.Should().Be(contratista.Id);
        (await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], new ObtenerCredencialesContratoAccesoQuery(contrato.Valor)))
            .Should().NotBeNull("null es la respuesta para un contrato que no se ve")
            .And.Match<CredencialesContratoDto>(c => c.PuedeGestionar);
        var bitacora = await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id],
            new ObtenerBitacoraIngresosQuery(Desde: DiaDeNegocio.Hoy().AddDays(-1), Hasta: DiaDeNegocio.Hoy()));
        bitacora.Ingresos.Elementos.Should().ContainSingle()
            .Which.Should().Match<IngresoBitacoraDto>(x => x.EntradaId == entradaId && x.Centro == "Nave norte");
    }

    /// <summary>
    /// Vincula la Empresa contratista con su Tenant TEC, que es lo que cuenta en el informe de cumplimiento, y registra una
    /// entrada de uno de sus Trabajadores en el Centro.
    /// </summary>
    private async Task<Guid> SembrarEntradaAsync(Guid contratoId, Guid centroId, Guid empresaContratistaId)
    {
        await using var contexto = ContextoDeSiembra(_tce.Id);
        (await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == contratoId))
            .VincularTenantContratista(_otro.Id);
        var trabajador = Guid.NewGuid();
        var credencial = CredencialAcceso.Emitir(
            new CredencialAcceso.Sujeto(_otro.Id, trabajador, "Luis Gil", "12345678Z"), _administrador, DateTime.UtcNow, serieAnterior: null);
        contexto.CredencialesAcceso.Add(credencial);
        await contexto.SaveChangesAsync();
        var entrada = RegistroAcceso.Registrar(
            TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb,
            new RegistroAcceso.LugarRegistroAcceso(centroId, contratoId, empresaContratistaId),
            new RegistroAcceso.Sujeto(credencial.Id, _otro.Id, trabajador, "Luis Gil"),
            VeredictoRegistroAcceso.Autorizado, DateTime.UtcNow, DateTime.UtcNow, _administrador, null, Guid.NewGuid());
        contexto.RegistrosAcceso.Add(entrada);
        await contexto.SaveChangesAsync();
        return entrada.Id;
    }

    /// <summary>
    /// El alta de un Centro propio y la baja de su Empresa titular esperan el mismo candado: gana la que llega antes y la otra
    /// decide con lo que esa confirmó. Nunca quedan las dos, que sería un Centro activo con su Empresa dada de baja.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_alta_de_un_Centro_propio_y_la_baja_de_su_Empresa_a_la_vez_no_se_confirman_las_dos(bool primeroLaBaja)
    {
        var propia = new Empresa("Bodegas del Ebro S.L.", "B10380202");
        await using (var contexto = ContextoDeSiembra(_tce.Id))
        {
            contexto.Empresas.Add(propia);
            await contexto.SaveChangesAsync();
        }
        await SembrarLineaAsync(_tce.Id, dadaDeBaja: false, declaraSoloInbound: true);
        async Task<Error?> DarDeBajaAsync()
        {
            var r = await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], new EliminarEmpresaCommand(propia.Id));
            return r.EsFallido ? r.Error : null;
        }
        async Task<Error?> CrearAsync()
        {
            var r = await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], new CrearCentroPropioCommand("Nave norte", null, null, null));
            return r.EsFallido ? r.Error : null;
        }

        await using var retencion = ContextoDeSiembra(_tce.Id);
        await using var tx = await retencion.Database.BeginTransactionAsync();
        var clave = CandadoEmpresaPropia.Espacio + _tce.Id;
        await retencion.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({clave}, 0))");
        var pid = ((NpgsqlConnection)retencion.Database.GetDbConnection()).ProcessID;
        var primera = primeroLaBaja ? DarDeBajaAsync() : CrearAsync();
        await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, primera, "la primera debe esperar el candado");
        var segunda = primeroLaBaja ? CrearAsync() : DarDeBajaAsync();
        await tx.CommitAsync();

        (await primera).Should().BeNull("la que llega antes no encuentra nada que se lo impida");
        (await segunda)!.Codigo.Should().Be(primeroLaBaja ? CentroPropioErrores.SinEmpresaPropia.Codigo : "Empresa.TieneCentrosPropios");
        await using var lectura = ContextoDeSiembra(_tce.Id);
        (await lectura.Centros.IgnoreQueryFilters().CountAsync()).Should().Be(primeroLaBaja ? 0 : 1);
        (await lectura.Empresas.IgnoreQueryFilters().SingleAsync(e => e.Id == propia.Id)).EstaEliminado.Should().Be(primeroLaBaja);
    }

    /// <summary>La línea Inbound sin la declaración «solo Inbound» no basta: el Centro se vería en Outbound como el de un cliente.</summary>
    [Fact]
    public async Task Sin_la_declaracion_solo_Inbound_el_alta_del_Centro_propio_se_rechaza_sin_escribir()
    {
        await using (var contexto = ContextoDeSiembra(_tce.Id))
        {
            contexto.Empresas.Add(new Empresa("Bodegas del Ebro S.L.", "B10380202"));
            await contexto.SaveChangesAsync();
        }
        await SembrarLineaAsync(_tce.Id, dadaDeBaja: false);

        var resultado = await EnviarComoAdministradorAsync(
            _tce.Id, [_tce.Id], new CrearCentroPropioCommand("Nave norte", null, null, null));

        resultado.Error.Codigo.Should().Be(CentroPropioErrores.NoDisponible.Codigo);
        await using var lectura = ContextoDeSiembra(_tce.Id);
        (await lectura.Centros.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
    }

    /// <summary>
    /// No hay índice único por nombre: quien lo impide es el candado. El test lo retiene hasta que la primera alta lo espera; si el
    /// alta no lo tomara, esa espera no se vería y la prueba fallaría ahí.
    /// </summary>
    [Fact]
    public async Task Dos_altas_a_la_vez_con_el_mismo_nombre_crean_un_solo_Centro_propio()
    {
        await using (var contexto = ContextoDeSiembra(_tce.Id))
        {
            contexto.Empresas.Add(new Empresa("Bodegas del Ebro S.L.", "B10380202"));
            await contexto.SaveChangesAsync();
        }
        await SembrarLineaAsync(_tce.Id, dadaDeBaja: false, declaraSoloInbound: true);

        await using var retencion = ContextoDeSiembra(_tce.Id);
        await using var tx = await retencion.Database.BeginTransactionAsync();
        var clave = CandadoEmpresaPropia.Espacio + _tce.Id;
        await retencion.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({clave}, 0))");
        var pid = ((NpgsqlConnection)retencion.Database.GetDbConnection()).ProcessID;
        var primera = EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], new CrearCentroPropioCommand("Nave 1", null, null, null));
        await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, primera, "la primera alta debe esperar el candado");
        var segunda = EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], new CrearCentroPropioCommand(" nave 1 ", null, null, null));
        await tx.CommitAsync();
        var resultados = await Task.WhenAll(primera, segunda);

        resultados.Should().ContainSingle(r => r.EsExitoso);
        resultados.Should().ContainSingle(r => r.EsFallido).Which.Error.Codigo.Should().Be(CentroPropioErrores.NombreDuplicado.Codigo);
        await using var lectura = ContextoDeSiembra(_tce.Id);
        (await lectura.Centros.IgnoreQueryFilters().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Sin_linea_Inbound_el_alta_del_Centro_propio_se_deniega_en_la_puerta()
    {
        await using (var contexto = ContextoDeSiembra(_tce.Id))
        {
            contexto.Empresas.Add(new Empresa("Bodegas del Ebro S.L.", "B10380202"));
            await contexto.SaveChangesAsync();
        }

        var resultado = await EnviarComoAdministradorAsync(_tce.Id, [], new CrearCentroPropioCommand("Nave norte", null, null, null));

        resultado.Error.Codigo.Should().Be(ErroresPuertaLineaInbound.SinLineaInbound.Codigo);
        await using var lectura = ContextoDeSiembra(_tce.Id);
        (await lectura.Centros.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(EstadoProductoContratado.Finalizado, false)]
    [InlineData(EstadoProductoContratado.Vigente, false)]
    [InlineData(EstadoProductoContratado.Vigente, true)]
    public async Task El_alta_directa_del_contrato_de_acceso_solo_escribe_con_linea_Inbound_vigente(
        EstadoProductoContratado? estadoLinea, bool perderRespuestaDelCommit)
    {
        var hoy = DiaDeNegocio.Hoy();
        var clienteEmpresarial = Empresa.CrearComoCliente("Cliente empresarial del Centro", "B10380186", false, null, null);
        var empresaContratista = Empresa.CrearComoContraparte("Montajes Moncayo S.L.", "B10380194");
        var centro = new Centro(clienteEmpresarial.Id, clienteEmpresarial.Id, "Nave norte");
        var actividad = new ActividadCatalogo("montaje-prueba", "Montaje");
        await using (var contexto = ContextoDeSiembra(_tce.Id))
        {
            contexto.CatalogoActividades.Add(actividad);
            contexto.Empresas.AddRange(clienteEmpresarial, empresaContratista);
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
        }

        if (estadoLinea is not null)
            await SembrarLineaAsync(_tce.Id, dadaDeBaja: estadoLinea == EstadoProductoContratado.Finalizado);

        var alta = new CrearContratoAccesoCommand(clienteEmpresarial.Id, centro.Id, empresaContratista.Id, hoy, null, null,
            ContactoNombre: "Ana Pérez", ContactoCorreo: "ana@example.com")
        { ActividadIds = [actividad.Id] };
        await using var corte = perderRespuestaDelCommit
            ? new CorteDeRespuestaDelCommit(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena))
            : null;
        var resultado = await EnviarComoAdministradorAsync(_tce.Id, estadoLinea is null ? [] : [_tce.Id], alta, corte: corte);
        if (corte is not null)
        {
            corte.RespuestaDescartada.Should().BeTrue();
            corte.FalloDeTransporte.Should().BeTrue();
            corte.CommitObservado.Should().BeFalse();
            corte.IntentosDeConfirmacion.Should().Be(1);
        }

        await using var lectura = ContextoDeSiembra(_tce.Id);
        if (estadoLinea != EstadoProductoContratado.Vigente)
        {
            resultado.EsFallido.Should().BeTrue();
            resultado.Error.Codigo.Should().Be(ErroresPuertaLineaInbound.SinLineaInbound.Codigo);
            (await lectura.ContratosAcceso.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
            (await lectura.ParticipacionesContratoAcceso.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
            (await lectura.ActividadesContrato.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
            (await lectura.RegistrosAuditoria.IgnoreQueryFilters().AnyAsync(r =>
                r.EntidadTipo == nameof(ContratoAcceso) || r.EntidadTipo == nameof(ParticipacionContratoAcceso))).Should().BeFalse();
            return;
        }

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? $"código: {resultado.Error.Codigo}" : string.Empty);
        if (perderRespuestaDelCommit)
        {
            var repetido = await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], alta);
            repetido.Valor.Should().Be(resultado.Valor);
        }
        var contrato = await lectura.ContratosAcceso.IgnoreQueryFilters().SingleAsync();
        (contrato.Id, contrato.TenantId, contrato.CentroId).Should().Be((resultado.Valor, _tce.Id, centro.Id));
        var incorporada = await lectura.ActividadesContrato.IgnoreQueryFilters().SingleAsync();
        (incorporada.TenantId, incorporada.ContratoAccesoId, incorporada.ActividadId, incorporada.AnadidaPorUsuarioId)
            .Should().Be((_tce.Id, contrato.Id, actividad.Id, _administrador));
        var participacion = await lectura.ParticipacionesContratoAcceso.IgnoreQueryFilters().SingleAsync();
        (participacion.ContratoAccesoId, participacion.EmpresaContratistaId).Should().Be((contrato.Id, empresaContratista.Id));
        (await lectura.RegistrosAuditoria.IgnoreQueryFilters().CountAsync(r =>
            r.EntidadTipo == nameof(ContratoAcceso) && r.EntidadId == contrato.Id && r.Accion == "Creado")).Should().Be(1);
        (await lectura.RegistrosAuditoria.IgnoreQueryFilters().CountAsync(r =>
            r.EntidadTipo == nameof(ParticipacionContratoAcceso) && r.EntidadId == participacion.Id && r.Accion == "Creado")).Should().Be(1);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task El_alta_agrupada_confirma_o_deshace_contratos_participaciones_y_auditoria(bool conLinea, bool bajaDelSegundo)
    {
        var titularDelCentro = Empresa.CrearComoCliente("Cliente empresarial del Centro", "B10380186", false, null, null);
        var empresaContratista = Empresa.CrearComoContraparte("Montajes Moncayo S.L.", "B10380194");
        var centros = new[]
        {
            new Centro(titularDelCentro.Id, titularDelCentro.Id, "Nave norte"),
            new Centro(titularDelCentro.Id, titularDelCentro.Id, "Nave sur"),
        }.OrderBy(c => c.Id).ToArray();
        await using (var contexto = ContextoDeSiembra(_tce.Id))
        {
            contexto.Empresas.AddRange(titularDelCentro, empresaContratista);
            contexto.Centros.AddRange(centros);
            await contexto.SaveChangesAsync();
            if (bajaDelSegundo)
            {
                centros[1].MarcarComoEliminado(_administrador);
                await contexto.SaveChangesAsync();
            }
        }
        if (conLinea)
            await SembrarLineaAsync(_tce.Id, dadaDeBaja: false);

        // El segundo en orden de escritura va primero en la selección. Su baja debe revertir el primer SaveChanges.
        var primero = new CrearContratoAccesoCommand(titularDelCentro.Id, centros[1].Id, empresaContratista.Id,
            DiaDeNegocio.Hoy(), null, null, ContactoNombre: "Ana Pérez", ContactoCorreo: "ana@example.com");
        var alta = new CrearContratosAccesoCommand(primero, [centros[0].Id]);
        var guardadosEnTransaccion = new HashSet<Guid>();
        var resultado = await EnviarComoAdministradorAsync(_tce.Id, conLinea ? [_tce.Id] : [], alta, contexto =>
        {
            if (contexto.Database.CurrentTransaction is not null)
                guardadosEnTransaccion.UnionWith(contexto.ContratosAcceso.Local.Select(c => c.CentroId));
        });

        await using var lectura = ContextoDeSiembra(_tce.Id);
        var contratos = await lectura.ContratosAcceso.IgnoreQueryFilters().ToListAsync();
        var participaciones = await lectura.ParticipacionesContratoAcceso.IgnoreQueryFilters().ToListAsync();
        var auditoria = await lectura.RegistrosAuditoria.IgnoreQueryFilters()
            .Where(r => r.EntidadTipo == nameof(ContratoAcceso) || r.EntidadTipo == nameof(ParticipacionContratoAcceso))
            .ToListAsync();
        if (!conLinea || bajaDelSegundo)
        {
            resultado.EsFallido.Should().BeTrue();
            if (!conLinea)
            {
                resultado.Error.Codigo.Should().Be(ErroresPuertaLineaInbound.SinLineaInbound.Codigo);
                guardadosEnTransaccion.Should().BeEmpty();
            }
            else
            {
                CrearContratosAccesoCommand.IndiceDelFallo(resultado.Error).Should().Be(0);
                guardadosEnTransaccion.Should().ContainSingle("la prueba debe observar el primer guardado antes de la reversión")
                    .Which.Should().Be(centros[0].Id);
            }
            contratos.Should().BeEmpty();
            participaciones.Should().BeEmpty();
            auditoria.Should().BeEmpty();
            return;
        }

        resultado.Valor.Should().Be(2);
        (await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], alta)).Valor.Should().Be(2);
        (await lectura.ContratosAcceso.AsNoTracking().CountAsync(c => c.OperacionAltaId == primero.OperacionAltaId)).Should().Be(2);
        var distinta = alta with { Primero = primero with { Nombre = "Otra carga" } };
        (await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], distinta)).Error.Codigo
            .Should().Be("ContratoAcceso.OperacionEnConflicto");
        guardadosEnTransaccion.Should().BeEquivalentTo(alta.CentroIds);
        contratos.Select(c => c.CentroId).Should().BeEquivalentTo(alta.CentroIds);
        participaciones.Select(p => p.ContratoAccesoId).Should().BeEquivalentTo(contratos.Select(c => c.Id));
        foreach (var contrato in contratos)
        {
            contrato.TenantId.Should().Be(_tce.Id);
            var participacion = participaciones.Single(p => p.ContratoAccesoId == contrato.Id);
            participacion.EmpresaContratistaId.Should().Be(empresaContratista.Id);
            auditoria.Should().ContainSingle(r => r.EntidadId == contrato.Id && r.Accion == "Creado");
            auditoria.Should().ContainSingle(r => r.EntidadId == participacion.Id && r.Accion == "Creado");
        }
    }

    [Theory]
    [InlineData("RiesgoContrato.Invalido")]
    [InlineData("ActividadContrato.ActividadNoEncontrada")]
    [InlineData("ContratoAcceso.CentroNoEncontrado")]
    [InlineData(null)]
    public async Task El_alta_desde_un_contrato_finalizado_copia_todos_los_riesgos_como_propuestas_o_ninguno(string? error)
    {
        var hoy = DiaDeNegocio.Hoy();
        var empresa = Empresa.CrearComoCliente("Cliente empresarial del Centro", "B10380186", false, null, null);
        var anterior = Empresa.CrearComoContraparte("Empresa anterior", "B10380194");
        var nueva = Empresa.CrearComoContraparte("Empresa nueva", "B10380202");
        var centro = new Centro(empresa.Id, empresa.Id, "Nave norte");
        var actividad = new ActividadCatalogo("montaje-prueba", "Montaje");
        var origen = ContratoAcceso.Crear(empresa.Id, centro.Id, anterior.Id, hoy.AddDays(-10), hoy, null);
        var tipos = new[] { RiesgoCatalogo.Nuevo("rx1", "Uno"), RiesgoCatalogo.Nuevo("rx2", "Dos") };
        var riesgos = tipos.Select(t => RiesgoContrato.Proponer(origen.Id, t, _administrador, null)).ToArray();
        await using (var db = ContextoDeSiembra(_tce.Id))
        {
            db.Empresas.AddRange(empresa, anterior, nueva);
            db.Centros.Add(centro);
            db.CatalogoActividades.Add(actividad);
            db.CatalogoRiesgos.AddRange(tipos);
            db.ContratosAcceso.Add(origen);
            await db.SaveChangesAsync();
            db.RiesgosContrato.AddRange(riesgos);
            await db.SaveChangesAsync();
            foreach (var riesgo in riesgos)
                riesgo.Validar(_administrador, DateTime.UtcNow);
            origen.Finalizar(hoy, hoy);
            await db.SaveChangesAsync();
        }
        await SembrarLineaAsync(_tce.Id, dadaDeBaja: false);
        var alta = new CrearContratoAccesoCommand(empresa.Id, centro.Id, nueva.Id, hoy.AddDays(1), null, null,
            ContactoNombre: "Ana Pérez", ContactoCorreo: "ana@example.com")
        {
            ActividadIds = [actividad.Id],
            RiesgosDeOrigen = new(origen.Id, origen.Version,
                [new(riesgos[0].Id, riesgos[0].Version), new(riesgos[1].Id, error == "RiesgoContrato.Invalido" ? riesgos[0].Version : riesgos[1].Version)])
        };
        await using var corte = error is not null ? null : new CorteDeRespuestaDelCommit(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        Result<Guid> resultado;
        if (error is "ActividadContrato.ActividadNoEncontrada" or "ContratoAcceso.CentroNoEncontrado")
        {
            await using var db = ContextoDeSiembra(_tce.Id);
            await using var tx = await db.Database.BeginTransactionAsync();
            await new ContratoAccesoRepository(db).BloquearVigenciaDelCentroAsync(centro.Id, default);
            var pid = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
            var creando = EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], alta);
            try
            {
                await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, creando, "el alta debe esperar al Centro");
                if (error == "ActividadContrato.ActividadNoEncontrada")
                    (await db.CatalogoActividades.SingleAsync(a => a.Id == actividad.Id)).Retirar();
                else
                    (await db.Empresas.SingleAsync(e => e.Id == nueva.Id)).MarcarComoEliminado(_administrador);
                await db.SaveChangesAsync();
                await tx.CommitAsync();
            }
            finally
            {
                if (db.Database.CurrentTransaction is not null)
                    await tx.RollbackAsync();
                resultado = await creando;
            }
        }
        else
            resultado = await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], alta, corte: corte);
        await using var lectura = ContextoDeSiembra(_tce.Id);
        if (error is not null)
        {
            resultado.Error.Codigo.Should().Be(error);
            (await lectura.ContratosAcceso.CountAsync()).Should().Be(1);
            (await lectura.ParticipacionesContratoAcceso.CountAsync()).Should().Be(1);
            (await lectura.RiesgosContrato.CountAsync()).Should().Be(2);
            (await lectura.ActividadesContrato.AnyAsync()).Should().BeFalse();
            return;
        }
        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : string.Empty);
        corte!.RespuestaDescartada.Should().BeTrue();
        (await lectura.ContratosAcceso.CountAsync()).Should().Be(2);
        (await lectura.ParticipacionesContratoAcceso.SingleAsync(p => p.ContratoAccesoId == resultado.Valor))
            .EmpresaContratistaId.Should().Be(nueva.Id);
        (await lectura.ActividadesContrato.SingleAsync()).ContratoAccesoId.Should().Be(resultado.Valor);
        var copiados = await lectura.RiesgosContrato.Where(r => r.ContratoAccesoId == resultado.Valor).ToListAsync();
        copiados.Select(r => r.RiesgoId).Should().BeEquivalentTo(tipos.Select(t => t.Id));
        copiados.Should().OnlyContain(r => !r.Validado && !r.Descartado && r.DescripcionOtro == null);
    }

    private async Task<Result> EnviarComoAdministradorAsync(Guid tenantId, Guid[] beneficiariosVisibles)
    {
        // El cambio de interruptor vuelve a comprobar la cuenta y su rol en el Tenant propietario.
        // La línea Inbound es la única diferencia de autorización entre los cuatro casos de la puerta.
        await using var contexto = ContextoDeSiembra(tenantId);
        var rol = await contexto.Roles.SingleAsync(r => r.Name == Roles.Administrador);
        contexto.Users.Add(new ApplicationUser
        {
            Id = _administrador,
            TenantId = tenantId,
            UserName = $"{_administrador:N}@caemanager.local",
            NormalizedUserName = $"{_administrador:N}@CAEMANAGER.LOCAL",
            Email = $"{_administrador:N}@caemanager.local",
            NormalizedEmail = $"{_administrador:N}@CAEMANAGER.LOCAL",
            NombreCompleto = "Administrador del Tenant TCE",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString()
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _administrador, RoleId = rol.Id });
        await contexto.SaveChangesAsync();

        return await EnviarComoAdministradorAsync(tenantId, beneficiariosVisibles,
            new CambiarInterruptorCadenaInboundCommand(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, VersionEsperada: 0));
    }

    private async Task<TRespuesta> EnviarComoAdministradorAsync<TRespuesta>(
        Guid tenantId, Guid[] beneficiariosVisibles, IRequest<TRespuesta> comando, Action<CaeManagerDbContext>? alGuardar = null,
        CorteDeRespuestaDelCommit? corte = null)
    {
        await using var servicios = ComponerAplicacion(tenantId, corte);
        await using var ambito = servicios.CreateAsyncScope();
        var contexto = Assert.IsType<CaeManagerDbContext>(ambito.ServiceProvider.GetRequiredService<ILineaInboundQueryContext>());
        if (corte is not null)
            contexto.Database.SetConnectionString(corte.Cadena);
        // Mantenemos abierta la conexión de la puerta hasta que termine el comando.
        await contexto.Database.OpenConnectionAsync();
        (await contexto.Database.SqlQueryRaw<string>(
            """SELECT session_user::text || '/' || current_user::text AS "Value" """).SingleAsync())
            .Should().Be("cae_app_runtime/cae_app_runtime");
        (await contexto.Database.SqlQuery<bool>($"""
            SELECT COALESCE(public.app_ctx_valido()
                AND public.app_ctx_tenant_id() = {tenantId}
                AND public.app_ctx_tenant_origen_id() = {tenantId}
                AND public.app_ctx_usuario_id() = {_administrador}, false) AS "Value"
            """).SingleAsync()).Should().BeTrue("la sesión debe acreditar al Administrador y al Tenant TCE de origen");

        // Sin el filtro global de EF ni el predicado por Tenant beneficiario de la puerta, solo actúa la RLS.
        (await contexto.Database.SqlQueryRaw<Guid>(
            """SELECT "TenantId" AS "Value" FROM public."ProductosContratados" """).ToListAsync())
            .Should().BeEquivalentTo(beneficiariosVisibles);

        if (alGuardar is not null)
            contexto.SavedChanges += (_, _) => alGuardar(contexto);
        return await ambito.ServiceProvider.GetRequiredService<ISender>().Send(comando);
    }

    /// <summary>
    /// La composición real de la aplicación, como <c>ComprobarCredencialBajoRuntimeTests</c>: el pipeline de MediatR, el
    /// handler, sus repositorios y el <see cref="CaeManagerDbContext"/> con ámbito salen del contenedor de producción, y el
    /// tráfico va como cae_app_runtime con el contexto firmado del Tenant activo. Del contenedor solo se sustituyen la persona
    /// de la sesión (Administrador con el papel de Tenant de origen), el Tenant actual, el actor de auditoría y el acceso
    /// a los datos del Tenant completo.
    /// </summary>
    private ServiceProvider ComponerAplicacion(Guid tenantId, CorteDeRespuestaDelCommit? corte)
    {
        var builder = PrepararAplicacionInbound(corte);
        builder.Services.AddScoped<IClienteActivoSeleccionado, SinTenantSeleccionado>();
        builder.Services.AddSingleton<ICurrentUserService>(new CurrentUserServiceFalso(
            _administrador, Roles.Administrador, tenantOrigenId: tenantId, papel: PapelActivo.TenantDeOrigen));
        builder.Services.AddSingleton<ITenantActual>(new TenantActualAmbiental { TenantId = tenantId });
        builder.Services.AddSingleton<IActorAuditoria>(new ActorFijo(ActorAuditoria.Normal(_administrador)));
        builder.Services.AddSingleton<IAlcanceDatosService>(new AlcanceDatosServiceFalso());
        return builder.Services.BuildServiceProvider();
    }

    private WebApplicationBuilder PrepararAplicacionInbound(CorteDeRespuestaDelCommit? corte)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CaeManagerDb"] = _cadena,
            ["ConnectionStrings:CaeManagerDbRuntime"] = BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            ["DataProtection:PermitirClavesSinCifrar"] = "true",
            ["AlmacenamientoArchivos:Ruta"] = Path.Combine(Path.GetTempPath(), "puerta-linea-inbound-" + Guid.NewGuid().ToString("N")),
        });
        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);
        if (corte is not null)
            builder.Services.ConfigureDbContext<CaeManagerDbContext>(opciones => opciones.AddInterceptors(corte));
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.TryAddSingleton(TimeProvider.System);
        // Nada de este test envía correo; si algo lo intentara, no sale.
        builder.Services.AddSingleton<IEmailService>(new ArnesPilotoOutbound.EspiaDeCorreo());
        return builder;
    }

    /// <summary>
    /// La siembra va con la conexión de pruebas, como en <c>LineaInboundVigenteBajoRuntimeTests</c>: la única vía de escritura
    /// de la aplicación es la de cae_app_aprovisionamiento, que prueba <c>ContratarLineaInboundPorAprovisionamientoTests</c>.
    /// </summary>
    private async Task SembrarLineaAsync(Guid tenantId, bool dadaDeBaja, bool declaraSoloInbound = false)
    {
        var linea = ProductoContratado.Contratar(LineaProductoContratado.Inbound, "cus_PagadorTalveg",
            TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, Desde, ahoraUtc: Desde,
            declaraSoloInbound: declaraSoloInbound);
        if (dadaDeBaja)
            linea.Finalizar(Desde.AddDays(1), ahoraUtc: Desde.AddDays(1));

        await using var contexto = ContextoDeSiembra(tenantId);
        contexto.ProductosContratados.Add(linea);
        await contexto.SaveChangesAsync();
    }

    /// <summary>Filas de configuración y de su historial; la conexión de pruebas se salta la RLS y ve las de todos.</summary>
    private async Task<(long Configuraciones, long Cambios)> ContarFilasAsync(Guid? tenantId = null)
    {
        var filtro = tenantId is { } id ? $"""WHERE "TenantId" = '{id}'""" : string.Empty;
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            $"""
            SELECT (SELECT count(*) FROM "ConfiguracionesInboundTenant" {filtro}),
                   (SELECT count(*) FROM "CambiosConfiguracionInbound" {filtro});
            """, conexion);
        await using var lector = await comando.ExecuteReaderAsync();
        await lector.ReadAsync();
        return (lector.GetInt64(0), lector.GetInt64(1));
    }

    private CaeManagerDbContext ContextoDeSiembra(Guid tenantId)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadena, n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenant))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
