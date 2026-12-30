using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;
using CaeManager.Application.Auditoria;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.AccesoFisico.Informes;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AccesoFisico;

/// <summary>
/// Bitácora de ingresos (AF-08a) bajo <c>cae_app_runtime</c> con contexto firmado. El Tenant TCE X tiene dos Clientes
/// empresariales, A y B, cada uno con su Centro y su contrato de acceso; el Tenant TCE Y, el suyo. Las dos credenciales son del
/// mismo Trabajador del Tenant TEC T. Lo que prueba la base, y no el doble de Application: que <see cref="ObtenerBitacoraIngresosQuery"/>
/// traduce a SQL la subconsulta de la salida emparejada, las de los nombres de Centro y Empresa contratista, el filtro de
/// cartera por contrato, el de Trabajador sin distinguir mayúsculas y los días de «Desde» y «Hasta»; y que bajo la RLS un
/// Tenant TCE no ve los registros del otro aunque el Trabajador sea el mismo. Que no los empareje no lo fija este test: el
/// Centro de Y es otro, y la condición de mismo Centro ya descarta su salida (los Id de Centro son únicos); el aislamiento
/// del emparejado lo dan el filtro de Tenant y la RLS del DbSet.
/// </summary>
public partial class BitacoraIngresosBajoRuntimeTests : IAsyncLifetime
{
    private static readonly DateOnly Dia = new(2026, 11, 10);

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tceX = new("Tenant TCE X");
    private readonly Tenant _tceY = new("Tenant TCE Y");
    private readonly Tenant _tecT = new("Tenant TEC T");
    private readonly Guid _usuarioX = Guid.NewGuid();
    private readonly Guid _usuarioY = Guid.NewGuid();
    private readonly Guid _trabajador = Guid.NewGuid();
    private Lugar _a = null!;
    private Lugar _b = null!;
    private Lugar _y = null!;

    private sealed record Lugar(RegistroAcceso.LugarRegistroAcceso Sitio, Guid ClienteEmpresarialId, Guid Credencial);

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tceX.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tceX, _tceY, _tecT);
            var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(contexto, _usuarioX, _tceX.Id, roles[Roles.GestorCae]);
            Cuenta(contexto, _usuarioY, _tceY.Id, roles[Roles.GestorCae]);
            await contexto.SaveChangesAsync();
        }

        var credencialX = await EmitirAsync(_tceX, _usuarioX);
        _a = await SembrarAsync(_tceX, "Cliente empresarial A", "B10380186", "Nave logística norte", "Montajes Moncayo S.L.", "B10380194", credencialX);
        _b = await SembrarAsync(_tceX, "Cliente empresarial B", "B10380210", "Planta sur", "Otra contratista S.L.", "B10380202", credencialX);
        _y = await SembrarAsync(_tceY, "Cliente empresarial de Y", "B10380186", "Nave de Y", "Montajes Moncayo S.L.", "B10380194",
            await EmitirAsync(_tceY, _usuarioY));
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Traduce_a_SQL_el_emparejado_y_los_nombres_y_cada_Tenant_TCE_ve_solo_lo_suyo()
    {
        var entradaA = await EntrarAsync(_tceX, _usuarioX, _a, A(8));
        // Dos salidas sobre la misma entrada abierta, la más tardía guardada primero: cuenta la primera en el tiempo.
        await SalirAsync(_tceX, _usuarioX, entradaA, A(17));
        await SalirAsync(_tceX, _usuarioX, entradaA, A(16, 5), MedioRegistroAcceso.Manual);
        var entradaB = (await EntrarAsync(_tceX, _usuarioX, _b, A(9))).Id;
        // El mismo Trabajador entra en Y antes de la salida de X en A, y sale de Y entre medias: nada de Y cruza a X.
        var entradaY = await EntrarAsync(_tceY, _usuarioY, _y, A(7));
        await SalirAsync(_tceY, _usuarioY, entradaY, A(12));

        var deX = await ConsultarAsync(_tceX, _usuarioX, new ObtenerBitacoraIngresosQuery());
        var deY = await ConsultarAsync(_tceY, _usuarioY, new ObtenerBitacoraIngresosQuery());

        deX.Ingresos.TotalElementos.Should().Be(2);
        deX.EntradasSinSalida.Should().Be(1);
        deX.Ingresos.Elementos.Select(i => (i.EntradaId, i.SalidaUtc, i.Centro, i.EmpresaContratista, i.Trabajador)).Should().Equal(
            (entradaB, (DateTime?)null, "Planta sur", "Otra contratista S.L.", "Ana Pérez"),
            (entradaA.Id, (DateTime?)A(16, 5), "Nave logística norte", "Montajes Moncayo S.L.", "Ana Pérez"));
        deX.Ingresos.Elementos.Select(i => i.SalidaSinCarne).Should().Equal([false, true], "la salida que cierra la fila es la registrada sin carné");
        deY.Ingresos.Elementos.Should().ContainSingle()
            .Which.Should().Match<IngresoBitacoraDto>(i => i.EntradaId == entradaY.Id && i.SalidaUtc == A(12) && !i.SalidaSinCarne && i.Centro == "Nave de Y");
    }

    [Fact]
    public async Task Evacuacion_solo_entrega_con_traza_firme_del_Tenant_TCE_y_sin_contenido_personal()
    {
        await EntrarAsync(_tceX, _usuarioX, _a, A(8));
        await EntrarAsync(_tceY, _usuarioY, _y, A(9));
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        var usuario = new CurrentUserServiceFalso(_usuarioX, papel: PapelActivo.TenantDeOrigen);
        var actor = new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioX));
        var puerta = new AutorizacionInboundQuePermite();
        using var servicios = new ServiceCollection()
            .AddSingleton<IRequestHandler<ObtenerPresentesAhoraDelCentroQuery, PresentesAhoraDto>>(
                new ObtenerPresentesAhoraDelCentroQueryHandler(contexto, contexto, contexto, new AlcanceDatosServiceFalso(),
                    puerta, usuario))
            .BuildServiceProvider();
        var registro = new RegistroExportacionService(actor,
            new RegistroAccesoDatoSensibleRepository(contexto, NullLogger<RegistroAccesoDatoSensibleRepository>.Instance));
        var handler = new ObtenerListaEvacuacionDelCentroQueryHandler(puerta, new Mediator(servicios), contexto,
            new InvalidadorAlcanceInerte(), usuario, actor, new TenantActualAmbiental { TenantId = _tceX.Id }, registro, TimeProvider.System,
            new NombresParaEvacuacion(contexto), new AlcanceDatosServiceFalso());

        await using (var externa = await contexto.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead))
        {
            (await handler.Handle(new(_a.Sitio.CentroId), default)).Should().BeNull();
            await externa.RollbackAsync();
        }
        (await handler.Handle(new(_y.Sitio.CentroId), default)).Should().BeNull();
        var copia = await handler.Handle(new(_a.Sitio.CentroId), default);
        copia!.Total.Should().Be(1);
        Encoding.UTF8.GetString(copia.Contenido).Should().Contain("Ana Pérez");

        await using var lectura = Contexto(_tceX.Id, _usuarioX);
        var traza = await lectura.RegistrosAuditoria.SingleAsync(r => r.Accion == RegistroAuditoria.AccionExportacion);
        traza.ActorRealUsuarioId.Should().Be(_usuarioX);
        traza.DatosDespues.Should().Contain("evacuacion").And.NotContain("Ana").And.NotContain(_trabajador.ToString());
        await using var otro = Contexto(_tceY.Id, _usuarioY);
        (await otro.RegistrosAuditoria.AnyAsync(r => r.Accion == RegistroAuditoria.AccionExportacion)).Should().BeFalse();
    }

    [Fact]
    public async Task Con_ambas_horas_empatadas_los_presentes_coinciden_con_el_ultimo_movimiento_de_PostgreSQL()
    {
        var dia = DiaDeNegocio.Hoy();
        var hora = DiaDeNegocio.InicioEnUtc(dia);
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        var repositorio = new RegistroAccesoRepository(contexto);
        var consulta = new ObtenerPresentesAhoraDelCentroQueryHandler(
            contexto, contexto, contexto, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), new CurrentUserServiceFalso(_usuarioX, papel: PapelActivo.TenantDeOrigen));

        foreach (var (lugar, ganaEntrada) in new[] { (_a, false), (_b, true) })
        {
            var sujeto = new RegistroAcceso.Sujeto(lugar.Credencial, _tecT.Id, _trabajador, "Ana Pérez");
            var entrada = RegistroAcceso.Registrar(TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb,
                lugar.Sitio, sujeto, VeredictoRegistroAcceso.Autorizado, hora, hora, _usuarioX, null, Guid.NewGuid());
            var salida = RegistroAcceso.RegistrarSalida(entrada, MedioRegistroAcceso.PorteriaWeb, sujeto,
                VeredictoRegistroAcceso.Autorizado, hora, hora, _usuarioX, null, Guid.NewGuid());
            var menor = Guid.CreateVersion7(new DateTimeOffset(hora));
            var mayor = Guid.CreateVersion7(new DateTimeOffset(hora.AddSeconds(1)));
            contexto.Entry(entrada).Property(r => r.Id).CurrentValue = ganaEntrada ? mayor : menor;
            contexto.Entry(salida).Property(r => r.Id).CurrentValue = ganaEntrada ? menor : mayor;
            contexto.RegistrosAcceso.AddRange(entrada, salida);
            await contexto.SaveChangesAsync();

            var ultimo = await repositorio.UltimoDelTrabajadorEnCentroAsync(lugar.Sitio.CentroId, _tecT.Id, _trabajador);
            var resultado = await consulta.Handle(new(lugar.Sitio.CentroId), CancellationToken.None);

            ultimo!.Id.Should().Be(mayor);
            resultado.Total.Should().Be(ultimo.Tipo == TipoRegistroAcceso.Entrada ? 1 : 0);

            var bitacora = await ConsultarAsync(_tceX, _usuarioX, new(lugar.Sitio.CentroId));
            bitacora.Ingresos.Elementos.Single().SalidaUtc.Should().Be(ganaEntrada ? null : hora);
            bitacora.EntradasSinSalida.Should().Be(resultado.Total);
            var informe = await InformarAsync(_tceX, _usuarioX, new(dia, dia, lugar.Sitio.CentroId));
            informe.Totales.IngresosSinSalida.Should().Be(resultado.Total);
            informe.Totales.Ingresos.Should().Be(ganaEntrada ? 0 : 1);
        }
    }

    [Fact]
    public async Task Una_salida_corregida_solo_cierra_la_ultima_de_dos_entradas_empatadas_en_hora_efectiva()
    {
        var hora = A(10);
        var sujeto = new RegistroAcceso.Sujeto(_a.Credencial, _tecT.Id, _trabajador, "Ana Pérez");
        RegistroAcceso Entrada(DateTime registrada) => RegistroAcceso.Registrar(
            TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb, _a.Sitio, sujeto,
            VeredictoRegistroAcceso.Autorizado, hora, registrada, _usuarioX, null, Guid.NewGuid());
        var primera = Entrada(hora);
        var segunda = Entrada(A(10, 1));
        var salida = RegistroAcceso.RegistrarSalida(segunda, MedioRegistroAcceso.PorteriaWeb, sujeto,
            VeredictoRegistroAcceso.Autorizado, A(9), A(9), _usuarioX, null, Guid.NewGuid());
        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            // El Id contradice el orden de registro y la hora de registro de la salida contradice la corrección.
            contexto.Entry(primera).Property(r => r.Id).CurrentValue = Guid.CreateVersion7(new DateTimeOffset(A(11)));
            contexto.Entry(segunda).Property(r => r.Id).CurrentValue = Guid.CreateVersion7(new DateTimeOffset(hora));
            contexto.RegistrosAcceso.AddRange(primera, segunda, salida);
            await contexto.SaveChangesAsync();
        }

        var bitacora = await ConsultarAsync(_tceX, _usuarioX, new());
        bitacora.Ingresos.Elementos.Single(i => i.EntradaId == primera.Id).SalidaUtc.Should().BeNull();
        bitacora.Ingresos.Elementos.Single(i => i.EntradaId == segunda.Id).SalidaUtc.Should().Be(hora);
        var informe = await InformarAsync(_tceX, _usuarioX, new(Dia, Dia));
        informe.Totales.Should().Be(new TotalesPermanenciaDto(1, 1, 1, 1, 1, TimeSpan.Zero));
    }

    [Fact]
    public async Task La_cartera_por_contrato_y_los_filtros_se_traducen_a_SQL()
    {
        var entradaA = (await EntrarAsync(_tceX, _usuarioX, _a, A(8))).Id;
        var entradaB = (await EntrarAsync(_tceX, _usuarioX, _b, A(9))).Id;
        var otroDia = (await EntrarAsync(_tceX, _usuarioX, _a, DiaDeNegocio.InicioEnUtc(Dia.AddDays(1)))).Id;

        async Task<IEnumerable<Guid>> Ids(ObtenerBitacoraIngresosQuery consulta, IReadOnlyList<Guid>? cartera = null) =>
            (await ConsultarAsync(_tceX, _usuarioX, consulta, cartera)).Ingresos.Elementos.Select(i => i.EntradaId);

        (await Ids(new(), [_a.ClienteEmpresarialId])).Should().BeEquivalentTo([entradaA, otroDia],
            "un Gestor CAE sin Asignación de Cartera sobre el Cliente empresarial B no ve sus registros");
        (await Ids(new(), [])).Should().BeEmpty("cartera vacía");
        (await Ids(new(), [_y.ClienteEmpresarialId])).Should().BeEmpty("un Cliente empresarial de otro Tenant no abre nada");
        (await Ids(new(CentroId: _b.Sitio.CentroId))).Should().Equal([entradaB]);
        (await Ids(new(EmpresaContratistaId: _a.Sitio.EmpresaContratistaId))).Should().BeEquivalentTo([entradaA, otroDia]);
        // Letras ASCII: que upper() iguale también las acentuadas depende del LC_CTYPE de la base, y la búsqueda distingue tildes.
        (await Ids(new(Trabajador: " aNa "))).Should().HaveCount(3, "upper() en SQL, sin distinguir mayúsculas");
        (await Ids(new(Trabajador: "luis"))).Should().BeEmpty();
        (await Ids(new(Desde: Dia, Hasta: Dia))).Should().BeEquivalentTo([entradaA, entradaB], "«Hasta» incluye su día y no el siguiente");
        (await Ids(new(Desde: Dia.AddDays(1)))).Should().Equal([otroDia]);

        var pagina = await ConsultarAsync(_tceX, _usuarioX, new ObtenerBitacoraIngresosQuery(Pagina: 2, TamanoPagina: 2));
        pagina.Ingresos.TotalElementos.Should().Be(3);
        pagina.Ingresos.Elementos.Select(i => i.EntradaId).Should().Equal([entradaA], "orden por entrada descendente");
    }

    [Fact]
    public async Task Las_opciones_de_los_filtros_se_traducen_a_SQL_sin_repetir_y_con_la_cartera()
    {
        await EntrarAsync(_tceX, _usuarioX, _a, A(8));
        await EntrarAsync(_tceX, _usuarioX, _a, A(10));
        await EntrarAsync(_tceX, _usuarioX, _b, A(9));
        // Y tiene una Empresa contratista con la misma razón social: si cruzara a X, saldría un tercer nombre.
        await EntrarAsync(_tceY, _usuarioY, _y, A(7));
        var soloOpciones = new ObtenerBitacoraIngresosQuery(TamanoPagina: 1) { SoloOpciones = true };

        var todo = await ConsultarAsync(_tceX, _usuarioX, soloOpciones);
        var conCarteraA = await ConsultarAsync(_tceX, _usuarioX, soloOpciones, [_a.ClienteEmpresarialId]);

        todo.Centros.Should().BeEquivalentTo(
            [new OpcionFiltroBitacoraDto(_a.Sitio.CentroId, "Nave logística norte"), new OpcionFiltroBitacoraDto(_b.Sitio.CentroId, "Planta sur")],
            "las opciones salen de todos los ingresos visibles, no de la página de tamaño 1");
        todo.EmpresasContratistas.Select(e => e.Nombre).Should().BeEquivalentTo("Montajes Moncayo S.L.", "Otra contratista S.L.");
        conCarteraA.Centros.Should().ContainSingle().Which.Nombre.Should().Be("Nave logística norte");
        conCarteraA.EmpresasContratistas.Should().ContainSingle()
            .Which.Should().Be(new OpcionFiltroBitacoraDto(_a.Sitio.EmpresaContratistaId, "Montajes Moncayo S.L."));
    }

    [Fact]
    public async Task El_informe_de_permanencia_resume_el_mismo_universo_con_su_emparejado_y_su_cartera()
    {
        var cerrada = await EntrarAsync(_tceX, _usuarioX, _a, A(8));
        await SalirAsync(_tceX, _usuarioX, cerrada, A(12));
        await EntrarAsync(_tceX, _usuarioX, _b, A(9));
        var deY = await EntrarAsync(_tceY, _usuarioY, _y, A(7));
        await SalirAsync(_tceY, _usuarioY, deY, A(8));

        var todo = await InformarAsync(_tceX, _usuarioX, new ObtenerInformePermanenciaQuery(Dia, Dia));
        var conCarteraA = await InformarAsync(_tceX, _usuarioX, new ObtenerInformePermanenciaQuery(Dia, Dia), [_a.ClienteEmpresarialId]);
        var sinCartera = await InformarAsync(_tceX, _usuarioX, new ObtenerInformePermanenciaQuery(Dia, Dia), []);

        var ana = todo.PorTrabajador.Should().ContainSingle().Subject;
        (ana.Nombre, ana.Dias, ana.Frecuencia, ana.Permanencia, ana.Ingresos, ana.IngresosSinSalida)
            .Should().Be(("Ana Pérez", 1, (decimal?)1m, TimeSpan.FromHours(4), 1, 1));
        todo.PorCentro.Select(c => (c.Nombre, c.Dias, c.IngresosSinSalida)).Should().BeEquivalentTo(
            [("Nave logística norte", 1, 0), ("Planta sur", 0, 1)]);
        todo.PorEmpresaContratista.Select(e => e.Nombre).Should().BeEquivalentTo("Montajes Moncayo S.L.", "Otra contratista S.L.");
        conCarteraA.PorCentro.Should().ContainSingle().Which.Nombre.Should().Be("Nave logística norte");
        sinCartera.PorTrabajador.Should().BeEmpty("cartera vacía");
    }

    [Fact]
    public async Task Dos_Trabajadores_que_nada_mas_distingue_llevan_las_ultimas_cifras_del_documento_de_su_credencial()
    {
        var homonima = Guid.NewGuid();
        var credencial = await EmitirAsync(_tceX, _usuarioX, homonima, "X1234567L");
        await EntrarAsync(_tceX, _usuarioX, _a, A(8));
        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            contexto.RegistrosAcceso.Add(RegistroAcceso.Registrar(
                TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb, _a.Sitio,
                new RegistroAcceso.Sujeto(credencial, _tecT.Id, homonima, "Ana Pérez"),
                VeredictoRegistroAcceso.Autorizado, A(9), DateTime.UtcNow, _usuarioX, null, Guid.NewGuid()));
            await contexto.SaveChangesAsync();
        }

        var informe = await InformarAsync(_tceX, _usuarioX, new ObtenerInformePermanenciaQuery(Dia, Dia));

        informe.PorTrabajador.Select(t => t.Procedencia!.UltimasCifrasDocumento).Should().BeEquivalentTo("678", "567");
    }

    [Fact]
    public async Task La_permanencia_limita_cada_lectura_y_no_pierde_entradas_del_mismo_instante_entre_lotes()
    {
        await using (var altas = Contexto(_tceX.Id, _usuarioX))
        {
            for (var i = 0; i < 1025; i++)
                altas.RegistrosAcceso.Add(RegistroAcceso.Registrar(
                    TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb, _a.Sitio,
                    new RegistroAcceso.Sujeto(_a.Credencial, _tecT.Id, _trabajador, "Ana Pérez"),
                    VeredictoRegistroAcceso.Autorizado, A(8), DateTime.UtcNow, _usuarioX, null, Guid.NewGuid()));
            await altas.SaveChangesAsync();
        }

        var observador = new LecturasDeIngresos();
        await using var contexto = Contexto(_tceX.Id, _usuarioX, observador);
        var informe = await new ObtenerInformePermanenciaQueryHandler(contexto, contexto, contexto, contexto,
            new AlcanceDatosServiceFalso([_a.ClienteEmpresarialId], empresaIds: []),
            new AutorizacionInboundQuePermite(), new CurrentUserServiceFalso(_usuarioX, papel: PapelActivo.TenantDeOrigen))
            .Handle(new(Dia, Dia), default);

        // Mutaciones: materializar todo de una vez o avanzar solo por la fecha sin desempatar por Id.
        informe.Totales.Should().Be(new TotalesPermanenciaDto(1, 1, 1, 0, 1025, TimeSpan.Zero));
        informe.PorEmpresaContratista.Single().Nombre.Should().BeNull(
            "la Asignación de Cartera permite contar los ingresos, pero no leer la razón social de esta Empresa");
        observador.Lecturas.Should().HaveCount(3);
        observador.Lecturas.Should().OnlyContain(n => n <= 513, "cada lote admite 512 filas y la lectura de fin");
        // La entrada y su salida descartan cada una la rectificada con un NOT EXISTS por índice: no crece con las filas.
        observador.LecturasPorLote.Should().Equal(4, 4, 4);
    }

    [Fact]
    public async Task El_emparejado_busca_por_Trabajador_en_el_indice_y_no_recorre_los_movimientos_del_Centro()
    {
        await using (var altas = Contexto(_tceX.Id, _usuarioX))
        {
            for (var i = 0; i < 200; i++)
            {
                var trabajador = Guid.NewGuid();
                var credencial = CredencialAcceso.Emitir(
                    new CredencialAcceso.Sujeto(_tecT.Id, trabajador, "Ana Pérez", "12345678Z"), _usuarioX, DateTime.UtcNow, serieAnterior: null);
                altas.CredencialesAcceso.Add(credencial);
                for (var dia = 0; dia < 5; dia++)
                    altas.RegistrosAcceso.Add(RegistroAcceso.Registrar(
                        TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb, _a.Sitio,
                        new RegistroAcceso.Sujeto(credencial.Id, _tecT.Id, trabajador, "Ana Pérez"),
                        VeredictoRegistroAcceso.Autorizado, A(8).AddDays(dia).AddSeconds(i), DateTime.UtcNow, _usuarioX, null, Guid.NewGuid()));
            }

            await altas.SaveChangesAsync();
        }

        await using (var propietario = Contexto(_tceX.Id))
            await propietario.Database.ExecuteSqlRawAsync("ANALYZE public.\"RegistrosAcceso\"");

        var planes = new PlanesDelEmparejado();
        await using var contexto = Contexto(_tceX.Id, _usuarioX, planes);
        var bitacora = await new ObtenerBitacoraIngresosQueryHandler(contexto, contexto, contexto, contexto, new AlcanceDatosServiceFalso(),
                new AutorizacionInboundQuePermite(), new CurrentUserServiceFalso(_usuarioX, papel: PapelActivo.TenantDeOrigen))
            .Handle(new ObtenerBitacoraIngresosQuery(Desde: Dia, Hasta: Dia.AddDays(4)), CancellationToken.None);

        bitacora.Ingresos.TotalElementos.Should().Be(1000);
        planes.Planes.Should().HaveCount(2, "la página y el recuento de entradas sin salida emparejan");
        planes.Planes.Should().OnlyContain(p => p.Contains("IX_RegistrosAcceso_CronologiaPorTrabajador", StringComparison.Ordinal));
        planes.Planes.Should().OnlyContain(p => p.Split('\n').Any(linea => linea.Contains("Index Cond", StringComparison.Ordinal)
            && linea.Contains("\"TrabajadorOrigenId\"", StringComparison.Ordinal) && linea.Contains("\"OcurridoEnUtc\"", StringComparison.Ordinal)));
    }

    /// <summary>
    /// <see cref="OrdenRegistroAcceso.MovimientosEfectivos"/> solo mira qué entrada cita la rectificación. Que las dos sean del mismo
    /// Tenant, Centro y Trabajador, y que lo citado sea una entrada abierta, lo exige la base también a quien escribe SQL directo.
    /// </summary>
    [Fact]
    public async Task La_base_no_guarda_una_rectificacion_que_no_sea_de_su_misma_entrada()
    {
        var cerrada = await EntrarAsync(_tceX, _usuarioX, _a, A(7));
        await SalirAsync(_tceX, _usuarioX, cerrada, A(8));
        var abierta = await EntrarAsync(_tceX, _usuarioX, _a, A(9));
        var deY = await EntrarAsync(_tceY, _usuarioY, _y, A(9));
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        var salidaId = await contexto.RegistrosAcceso.Where(r => r.Tipo == TipoRegistroAcceso.Salida).Select(r => r.Id).SingleAsync();

        // Copia la entrada abierta como su rectificación y cambia solo lo que se le pide.
        async Task<string> RectificarAsync(params (string Columna, object? Valor)[] cambios)
        {
            var fila = new Dictionary<string, object?>
            {
                ["Id"] = Guid.NewGuid(),
                ["ClaveIdempotencia"] = Guid.NewGuid(),
                ["Tipo"] = "Rectificacion",
                ["Medio"] = "Manual",
                ["VeredictoAlRegistrar"] = "NoAutorizado",
                ["EntradaRectificadaId"] = abierta.Id,
            };
            foreach (var (columna, valor) in cambios)
                fila[columna] = valor;
            try
            {
                await contexto.Database.ExecuteSqlRawAsync(
                    """INSERT INTO "RegistrosAcceso" SELECT (jsonb_populate_record(e, @fila::jsonb)).* FROM "RegistrosAcceso" e WHERE e."Id" = @entrada""",
                    new NpgsqlParameter("fila", System.Text.Json.JsonSerializer.Serialize(fila)), new NpgsqlParameter("entrada", abierta.Id));
                return "guardada";
            }
            catch (PostgresException error)
            {
                return error.SqlState;
            }
        }

        const string disparador = PostgresErrorCodes.RaiseException;
        const string restriccion = PostgresErrorCodes.CheckViolation;
        (await RectificarAsync(("TenantId", _tceY.Id))).Should().Be(disparador, "la fila es de otro Tenant");
        (await RectificarAsync(("EntradaRectificadaId", deY.Id))).Should().Be(disparador, "la entrada citada es de otro Tenant");
        (await RectificarAsync(("CentroId", _b.Sitio.CentroId))).Should().Be(disparador, "otro Centro");
        (await RectificarAsync(("CentroId", _b.Sitio.CentroId), ("ContratoAccesoId", _b.Sitio.ContratoAccesoId),
            ("EmpresaContratistaId", _b.Sitio.EmpresaContratistaId), ("ParticipacionContratoAccesoId", null)))
            .Should().Be(disparador, "otro Centro, con su propio contrato");
        (await RectificarAsync(("TrabajadorOrigenId", Guid.NewGuid()))).Should().Be(disparador, "otro Trabajador");
        (await RectificarAsync(("TenantOrigenId", _tceY.Id))).Should().Be(disparador, "un Trabajador de otro Tenant TEC");
        (await RectificarAsync(("EntradaRectificadaId", salidaId))).Should().Be(disparador, "cita una salida");
        (await RectificarAsync(("EntradaRectificadaId", cerrada.Id))).Should().Be(disparador, "cita una entrada ya cerrada");
        (await RectificarAsync(("EntradaRectificadaId", null))).Should().Be(disparador, "no cita ninguna entrada");
        (await RectificarAsync(("Tipo", "Entrada"))).Should().Be(restriccion, "una entrada no rectifica");
        (await RectificarAsync(("Tipo", "Salida"))).Should().Be(restriccion, "una salida no rectifica");

        (await RectificarAsync()).Should().Be("guardada", "control: sin cambios, la misma sentencia vale");
        (await RectificarAsync()).Should().Be(disparador, "la entrada ya está rectificada");
        var mover = () => contexto.Database.ExecuteSqlRawAsync(
            """UPDATE "RegistrosAcceso" SET "EntradaRectificadaId" = @otra WHERE "Tipo" = 'Rectificacion'""", new NpgsqlParameter("otra", cerrada.Id));
        (await mover.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Las_entradas_rectificadas_se_descartan_por_su_indice_unico_aunque_haya_muchas(bool conEstadisticas)
    {
        var plantilla = await EntrarAsync(_tceX, _usuarioX, _a, A(5));
        // 100 Trabajadores y 20 días: cada día, una entrada, su salida y otra entrada que se rectifica; el último día no sale nadie.
        const string copia = """
            INSERT INTO "RegistrosAcceso" SELECT (jsonb_populate_record(r, jsonb_build_object(
                'Id', gen_random_uuid(), 'ClaveIdempotencia', gen_random_uuid(), 'TrabajadorOrigenId', md5('t' || t)::uuid,
                'Tipo', '{0}', 'OcurridoEnUtc', r."OcurridoEnUtc" + d * interval '1 day' + interval '{1} hours'))).*
            FROM "RegistrosAcceso" r, generate_series(1, 100) t, generate_series(0, 19) d
            WHERE r."Id" = '{2}' AND ('{0}' = 'Entrada' OR d < 19);
            """;
        string Copiar(string tipo, int horas) => copia.Replace("{0}", tipo).Replace("{1}", horas.ToString()).Replace("{2}", plantilla.Id.ToString());
        await using (var conexion = new NpgsqlConnection(_cadena))
        {
            await conexion.OpenAsync();
            // Siembra por volumen: sin disparadores ni autovacuum, para decidir aquí si hay estadísticas.
            await using var siembra = new NpgsqlCommand($"""
                ALTER TABLE "RegistrosAcceso" SET (autovacuum_enabled = false);
                SET session_replication_role = replica;
                {Copiar("Entrada", 1)}{Copiar("Salida", 9)}{Copiar("Entrada", 11)}
                INSERT INTO "RegistrosAcceso" SELECT (jsonb_populate_record(e, jsonb_build_object(
                    'Id', gen_random_uuid(), 'ClaveIdempotencia', gen_random_uuid(), 'Tipo', 'Rectificacion', 'Medio', 'Manual',
                    'VeredictoAlRegistrar', 'NoAutorizado', 'EntradaRectificadaId', e."Id",
                    'OcurridoEnUtc', e."OcurridoEnUtc" + interval '5 minutes'))).*
                FROM "RegistrosAcceso" e JOIN "RegistrosAcceso" p ON p."Id" = '{plantilla.Id}'
                WHERE e."Tipo" = 'Entrada' AND mod(extract(epoch FROM e."OcurridoEnUtc" - p."OcurridoEnUtc")::bigint, 86400) = 11 * 3600;
                {(conEstadisticas ? "ANALYZE \"RegistrosAcceso\";" : string.Empty)}
                """, conexion);
            await siembra.ExecuteNonQueryAsync();
        }

        var planes = new PlanesDelEmparejado();
        await using var contexto = Contexto(_tceX.Id, _usuarioX, planes);
        var presentes = await new ObtenerPresentesAhoraDelCentroQueryHandler(contexto, contexto, contexto, new AlcanceDatosServiceFalso(),
                new AutorizacionInboundQuePermite(), new CurrentUserServiceFalso(_usuarioX, papel: PapelActivo.TenantDeOrigen))
            .Handle(new(_a.Sitio.CentroId), CancellationToken.None);

        presentes.Total.Should().Be(101, "la plantilla y los 100 cuya entrada del último día no se rectificó");
        planes.Planes.Should().ContainSingle().Which.Split("UX_RegistrosAcceso_Rectificacion").Should().HaveCount(3,
            "la entrada y el último movimiento descartan cada uno la rectificada por ese índice");
    }

    /// <summary>El plan, con la misma conexión y los mismos parámetros, de cada sentencia que empareja entradas y salidas.</summary>
    private sealed class PlanesDelEmparejado : DbCommandInterceptor
    {
        public List<string> Planes { get; } = [];

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            // Solo el emparejado desempata por la hora corregida.
            if (!command.CommandText.Contains("HoraCorregida", StringComparison.Ordinal))
                return result;
            await using var explicar = new NpgsqlCommand(
                "EXPLAIN " + command.CommandText, (NpgsqlConnection)command.Connection!, (NpgsqlTransaction?)command.Transaction);
            foreach (NpgsqlParameter parametro in command.Parameters)
                explicar.Parameters.Add(parametro.Clone());
            var plan = new StringBuilder();
            await using var lector = await explicar.ExecuteReaderAsync(cancellationToken);
            while (await lector.ReadAsync(cancellationToken))
                plan.AppendLine(lector.GetString(0));
            Planes.Add(plan.ToString());
            return result;
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task La_pagina_y_ambos_recuentos_conservan_la_misma_instantanea_si_hay_una_salida_concurrente(
        int pagina)
    {
        var entrada = await EntrarAsync(_tceX, _usuarioX, _a, A(8));
        var porteria = new AlTerminarElPrimerLote(async () =>
        {
            await SalirAsync(_tceX, _usuarioX, entrada, A(9));
            var nueva = await EntrarAsync(_tceX, _usuarioX, _a, A(11));
            await SalirAsync(_tceX, _usuarioX, nueva, A(12));
        });
        await using var contexto = Contexto(_tceX.Id, _usuarioX, porteria);
        var consulta = new ObtenerBitacoraIngresosQuery(Desde: Dia, Hasta: Dia, Pagina: pagina, TamanoPagina: 1);
        var resultado = await new ObtenerBitacoraIngresosQueryHandler(contexto, contexto, contexto, contexto,
            new AlcanceDatosServiceFalso(), new AutorizacionInboundQuePermite(),
            new CurrentUserServiceFalso(_usuarioX, papel: PapelActivo.TenantDeOrigen)).Handle(consulta, default);

        porteria.Hecho.Should().BeTrue("la escritura se confirmó después de la primera lectura");
        (resultado.Ingresos.TotalElementos, resultado.EntradasSinSalida).Should().Be((1, 1));
        if (pagina == 1)
        {
            var fila = resultado.Ingresos.Elementos.Should().ContainSingle().Which;
            fila.EntradaId.Should().Be(entrada.Id);
            fila.SalidaUtc.Should().BeNull();
        }
        else
            resultado.Ingresos.Elementos.Should().BeEmpty();

        var posterior = await ConsultarAsync(_tceX, _usuarioX, consulta);
        (posterior.Ingresos.TotalElementos, posterior.EntradasSinSalida).Should().Be((2, 0));
        posterior.Ingresos.Elementos.Should().ContainSingle().Which.SalidaUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task Sin_paginar_lo_que_la_porteria_confirma_entre_dos_lotes_no_repite_ni_cierra_ninguna_fila()
    {
        // La entrada más antigua es de otro Trabajador: su salida no puede ser de ninguna de las demás.
        var otroTrabajador = Guid.NewGuid();
        var otraCredencial = await EmitirAsync(_tceX, _usuarioX, otroTrabajador);
        var entradas = Enumerable.Range(0, 600).Select(i => RegistroAcceso.Registrar(
            TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb, _a.Sitio,
            i == 0
                ? new RegistroAcceso.Sujeto(otraCredencial, _tecT.Id, otroTrabajador, "Ana Pérez")
                : new RegistroAcceso.Sujeto(_a.Credencial, _tecT.Id, _trabajador, "Ana Pérez"),
            VeredictoRegistroAcceso.Autorizado, A(8).AddSeconds(i), DateTime.UtcNow, _usuarioX, null, Guid.NewGuid())).ToList();
        await using (var altas = Contexto(_tceX.Id, _usuarioX))
        {
            altas.RegistrosAcceso.AddRange(entradas);
            await altas.SaveChangesAsync();
        }

        // Tras el primer lote entra alguien más, en cabeza del orden, y sale quien ocupa la última fila, que va en el segundo.
        var porteria = new AlTerminarElPrimerLote(async () =>
        {
            await EntrarAsync(_tceX, _usuarioX, _a, A(12));
            await SalirAsync(_tceX, _usuarioX, entradas[0], A(13));
        });
        await using var contexto = Contexto(_tceX.Id, _usuarioX, porteria);
        var todo = await new ObtenerBitacoraIngresosQueryHandler(contexto, contexto, contexto, contexto, new AlcanceDatosServiceFalso(),
                new AutorizacionInboundQuePermite(), new CurrentUserServiceFalso(_usuarioX, papel: PapelActivo.TenantDeOrigen))
            .Handle(new(Desde: Dia, Hasta: Dia) { MaximoSinPaginar = 10_000 }, default);

        porteria.Hecho.Should().BeTrue("control: la portería escribió durante la lectura");
        todo.Ingresos.Elementos.Select(i => i.EntradaId).Should().Equal(entradas.AsEnumerable().Reverse().Select(e => e.Id));
        todo.Ingresos.Elementos.Should().OnlyContain(i => i.SalidaUtc == null);
        (await ConsultarAsync(_tceX, _usuarioX, new(Desde: Dia, Hasta: Dia))).Ingresos.TotalElementos.Should().Be(601);
        (await ConsultarAsync(_tceX, _usuarioX, new(Desde: Dia, Hasta: Dia) { MaximoSinPaginar = 10_000 })).Ingresos.Elementos[^1]
            .SalidaUtc.Should().NotBeNull("control: la salida sí cierra esa entrada en una lectura posterior");
    }

    private sealed class AlTerminarElPrimerLote(Func<Task> accion) : DbCommandInterceptor
    {
        public bool Hecho { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("RegistrosAcceso", StringComparison.Ordinal) && ++_lecturas == 2)
            {
                await accion();
                Hecho = true;
            }

            return result;
        }

        private int _lecturas;
    }

    private sealed class LecturasDeIngresos : DbCommandInterceptor
    {
        public List<int> Lecturas { get; } = [];
        public List<int> LecturasPorLote { get; } = [];

        public override InterceptionResult DataReaderDisposing(
            DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
        {
            if (command.CommandText.Contains("RegistrosAcceso", StringComparison.Ordinal))
            {
                Lecturas.Add(eventData.ReadCount);
                LecturasPorLote.Add(Regex.Matches(command.CommandText, "FROM (?:[a-z_]+\\.)?\"RegistrosAcceso\"").Count);
            }
            return base.DataReaderDisposing(command, eventData, result);
        }
    }

    private async Task<InformePermanenciaDto> InformarAsync(
        Tenant tce, Guid usuario, ObtenerInformePermanenciaQuery consulta, IReadOnlyList<Guid>? cartera = null)
    {
        await using var contexto = Contexto(tce.Id, usuario);
        return await new ObtenerInformePermanenciaQueryHandler(
                contexto, contexto, contexto, contexto, new AlcanceDatosServiceFalso(clienteIds: cartera),
                new AutorizacionInboundQuePermite(), new CurrentUserServiceFalso(usuario, papel: PapelActivo.TenantDeOrigen))
            .Handle(consulta, CancellationToken.None);
    }

    private async Task<BitacoraIngresosDto> ConsultarAsync(
        Tenant tce, Guid usuario, ObtenerBitacoraIngresosQuery consulta, IReadOnlyList<Guid>? cartera = null)
    {
        await using var contexto = Contexto(tce.Id, usuario);
        return await new ObtenerBitacoraIngresosQueryHandler(
                contexto, contexto, contexto, contexto, new AlcanceDatosServiceFalso(clienteIds: cartera),
                new AutorizacionInboundQuePermite(), new CurrentUserServiceFalso(usuario, papel: PapelActivo.TenantDeOrigen))
            .Handle(consulta, CancellationToken.None);
    }

    private static DateTime A(int hora, int minuto = 0) => DiaDeNegocio.InicioEnUtc(Dia).AddHours(hora).AddMinutes(minuto);

    private async Task<Guid> EmitirAsync(Tenant tce, Guid usuario, Guid? trabajador = null, string documento = "12345678Z")
    {
        await using var contexto = Contexto(tce.Id, usuario);
        var credencial = CredencialAcceso.Emitir(
            new CredencialAcceso.Sujeto(_tecT.Id, trabajador ?? _trabajador, "Ana Pérez", documento), usuario, DateTime.UtcNow, serieAnterior: null);
        contexto.CredencialesAcceso.Add(credencial);
        await contexto.SaveChangesAsync();
        return credencial.Id;
    }

    private async Task<Lugar> SembrarAsync(
        Tenant tce, string clienteNombre, string clienteCif, string centroNombre, string contratistaNombre, string contratistaCif, Guid credencial)
    {
        await using var contexto = Contexto(tce.Id);
        var cliente = Empresa.CrearComoCliente(clienteNombre, clienteCif, false, null, null);
        var contratista = new Empresa(contratistaNombre, contratistaCif);
        contexto.Empresas.AddRange(cliente, contratista);
        var centro = new Centro(cliente.Id, cliente.Id, centroNombre);
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();
        var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, Dia.AddDays(-30), null, null);
        contexto.ContratosAcceso.Add(contrato);
        await contexto.SaveChangesAsync();
        return new Lugar(new RegistroAcceso.LugarRegistroAcceso(centro.Id, contrato.Id, contratista.Id), cliente.Id, credencial);
    }

    private async Task<RegistroAcceso> EntrarAsync(Tenant tce, Guid usuario, Lugar lugar, DateTime ocurridoEnUtc)
    {
        await using var contexto = Contexto(tce.Id, usuario);
        var registro = RegistroAcceso.Registrar(
            TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb, lugar.Sitio,
            new RegistroAcceso.Sujeto(lugar.Credencial, _tecT.Id, _trabajador, "Ana Pérez"),
            VeredictoRegistroAcceso.Autorizado, ocurridoEnUtc, DateTime.UtcNow, usuario, null, Guid.NewGuid());
        contexto.RegistrosAcceso.Add(registro);
        await contexto.SaveChangesAsync();
        return registro;
    }

    // La salida sobre la entrada abierta que la abre, del mismo Trabajador y Tenant TEC (AF-06b).
    private async Task SalirAsync(
        Tenant tce, Guid usuario, RegistroAcceso entrada, DateTime ocurridoEnUtc, MedioRegistroAcceso medio = MedioRegistroAcceso.PorteriaWeb)
    {
        await using var contexto = Contexto(tce.Id, usuario);
        contexto.RegistrosAcceso.Add(RegistroAcceso.RegistrarSalida(
            entrada, medio,
            new RegistroAcceso.Sujeto(entrada.CredencialId, entrada.TenantOrigenId, entrada.TrabajadorOrigenId, entrada.SujetoNombre),
            VeredictoRegistroAcceso.Autorizado, ocurridoEnUtc, DateTime.UtcNow, usuario, null, Guid.NewGuid()));
        await contexto.SaveChangesAsync();
    }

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
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null, DbCommandInterceptor? observador = null)
    {
        ICurrentUserService? usuarioActual = usuario is { } id ? new CurrentUserServiceFalso(id, Roles.GestorCae, tenantOrigenId: tenantId) : null;
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuarioActual is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (observador is not null)
            opciones.AddInterceptors(observador);
        if (usuarioActual is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
