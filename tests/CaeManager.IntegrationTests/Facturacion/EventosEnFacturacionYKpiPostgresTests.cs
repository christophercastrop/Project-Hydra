using System.Text.Json;
using CaeManager.Application.Centros;
using CaeManager.Application.Facturacion;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Dashboard;
using CaeManager.Application.Common;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Facturacion.Queries.ObtenerResumenFacturacion;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Facturacion;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Reclamaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Facturacion;

/// <summary>
/// Los Proyectos de tipo Evento contra PostgreSQL real: la pantalla de Facturación los excluye
/// (<c>Proyectos.Tipo</c> se filtra en la propia consulta) y la estimación de KPI también. Comprueba que las dos
/// consultas traducen a SQL con el filtro; la cobertura por concepto y las mutaciones están en
/// <c>EventosEnFacturacionYKpiTests</c> (Application.Tests).
/// </summary>
public class EventosEnFacturacionYKpiPostgresTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private CaeManagerDbContext _contexto = null!;
    private Guid _tenant;
    private Guid _cliente;

    public async Task InitializeAsync()
    {
        var tenantPorAmbito = new TenantActualPorAmbito();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantPorAmbito))
            .Options;
        _contexto = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantPorAmbito);
        await _contexto.Database.MigrateAsync();

        var tenant = new Tenant("Tenant beneficiario con eventos");
        _contexto.Tenants.Add(tenant);
        await _contexto.SaveChangesAsync();
        _tenant = tenant.Id;

        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        var cliente = Empresa.CrearComoCliente("Festivales del Sur", "B12345674", false, null, null);
        var empresa = new Empresa("Montajes Escenario S.L.", "B87654323");
        _contexto.Empresas.AddRange(cliente, empresa);
        await _contexto.SaveChangesAsync();
        _cliente = cliente.Id;

        var centro = new Centro(cliente.Id, empresa.Id, "Recinto ferial");
        _contexto.Centros.Add(centro);
        await _contexto.SaveChangesAsync();

        var obra = Proyecto.Crear(cliente.Id, centro.Id, "Montaje de gradas", new DateOnly(2026, 3, 10), null, null);
        obra.Cerrar(new DateOnly(2026, 3, 20));
        var evento = Proyecto.Crear(
            cliente.Id, centro.Id, "Festival de primavera", new DateOnly(2026, 3, 5), new DateOnly(2026, 3, 8), null, TipoProyecto.Evento);
        _contexto.Proyectos.AddRange(obra, evento);
        await _contexto.SaveChangesAsync();

        var tecnicoDeObra = Trabajador.DeEmpresa(empresa.Id, "Homer", "Simpson", "77189989B");
        var tecnicoDeEvento = Trabajador.DeEmpresa(empresa.Id, "Marge", "Bouvier", "12345678Z");
        _contexto.Trabajadores.AddRange(tecnicoDeObra, tecnicoDeEvento);
        await _contexto.SaveChangesAsync();

        _contexto.ProyectosTecnicos.Add(new ProyectoTecnico(obra.Id, tecnicoDeObra.Id, new DateOnly(2026, 3, 10)));
        _contexto.ProyectosTecnicos.Add(new ProyectoTecnico(evento.Id, tecnicoDeEvento.Id, new DateOnly(2026, 3, 5)));
        _contexto.TarifasCliente.Add(TarifaCliente.Crear(cliente.Id, ConceptoFacturable.TecnicoAsignadoProyecto, 100m, "EUR"));
        _contexto.TarifasCliente.Add(TarifaCliente.Crear(cliente.Id, ConceptoFacturable.DiaProyectoAbierto, 1m, "EUR"));
        await _contexto.SaveChangesAsync();
    }

    [Fact]
    public async Task La_auditoria_real_de_smtp_exige_entrega_y_el_enlace_solo_no_identifica_el_destino()
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        var actual = new TenantActualPorAmbito();
        var usuario = Guid.NewGuid();
        var actor = new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(usuario));
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion)
            .AddInterceptors(new AuditoriaInterceptor(actor), new TenantSelladoInterceptor(actual))
            .Options;
        await using var contexto = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), actual);
        var mes = new MesCuadroDireccion(2027, 1);
        var alta = mes.InicioUtc;
        var baja = alta.AddDays(1);
        var centro = new CentroMedido(Guid.NewGuid(), _cliente, "Norte",
            new VidaDeRegistro { CreadoEnUtc = alta, EstaEliminado = true, EliminadoEnUtc = baja }, ViaAltaCentro.Outbound);
        var envio = EnvioReclamacion.Iniciar(usuario, new string('a', EnvioReclamacion.LongitudHuella), alta);
        contexto.EnviosReclamacion.Add(envio);
        (await MotivoAsync()).Should().Be(MotivoAltaCentro.SinActividad);
        envio.RegistrarEntrega("prueba@example.invalid", false);
        (await MotivoAsync()).Should().Be(MotivoAltaCentro.ActividadDesconocida);
        var reclamacion = Guid.NewGuid();
        envio.MarcarRegistrado(reclamacion);
        (await MotivoAsync()).Should().Be(MotivoAltaCentro.ActividadDesconocida);
        var cabecera = new RegistroAuditoria("ReclamacionDocumental", reclamacion, "Creado", null,
            JsonSerializer.Serialize(new { ClienteId = Guid.NewGuid() }), usuario, TipoActorAuditoria.Persona, usuario);
        contexto.RegistrosAuditoria.Add(cabecera);
        (await MotivoAsync()).Should().Be(MotivoAltaCentro.SinActividad);

        async Task<MotivoAltaCentro> MotivoAsync()
        {
            await contexto.SaveChangesAsync();
            // Situar el rastro real dentro del alta sin depender del reloj de la prueba.
            var filas = await contexto.RegistrosAuditoria
                .Where(r => r.TenantId == _tenant && ((r.EntidadTipo == "EnvioReclamacion" && r.EntidadId == envio.Id)
                    || (r.EntidadTipo == "ReclamacionDocumental" && r.EntidadId == envio.ReclamacionDocumentalId)))
                .Select(r => new ActoAuditado(r.EntidadTipo, r.EntidadId, alta.AddHours(1), r.DatosAntes == null,
                    r.DatosDespues)).ToListAsync();
            var actividad = new ActividadDeCentros([
                new ActoCentro("Alta", centro.Id, alta),
                .. filas.Select(ActividadDeCentros.Extraer),
                new ActoCentro("Baja", centro.Id, baja, Baja: baja),
            ]);
            return actividad.Motivo(centro, mes.FinUtc, mes.FinUtc);
        }
    }

    [Fact]
    public async Task Una_reclamacion_por_smtp_no_desajusta_ni_justifica_las_salidas_del_buzon_conectado()
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        var medicion = new MedicionMensualCuadroDireccion(new TenantActualPorAmbito(), _contexto, _contexto, _contexto,
            _contexto, _contexto, null!, auditoria: _contexto);
        var mes = new MesCuadroDireccion(2027, 1);
        var alta = mes.InicioUtc;
        var usuario = Guid.NewGuid();
        var otroClienteEmpresarial = Guid.NewGuid();
        var centro = new Centro(_cliente, (await _contexto.Centros.SingleAsync()).EmpresaId, "Sin actividad");
        centro.MarcarComoEliminado(usuario);
        _contexto.Entry(centro).Property(c => c.CreadoEnUtc).CurrentValue = alta;
        _contexto.Entry(centro).Property(c => c.EliminadoEnUtc).CurrentValue = alta.AddDays(1);
        _contexto.Centros.Add(centro);

        void Registrar(string tipo, Guid id, string accion, int hora, object datos)
        {
            var registro = new RegistroAuditoria(tipo, id, accion, accion == "Modificado" ? "{}" : null,
                JsonSerializer.Serialize(datos), usuario, TipoActorAuditoria.Persona, actorRealUsuarioId: usuario);
            _contexto.Entry(registro).Property(r => r.FechaUtc).CurrentValue = alta.AddHours(hora);
            _contexto.RegistrosAuditoria.Add(registro);
        }

        var buzon = EnvioReclamacion.Iniciar(usuario, new string('b', EnvioReclamacion.LongitudHuella), alta);
        void Anotar(bool smtp, int hora)
        {
            var envio = smtp ? EnvioReclamacion.Iniciar(usuario, new string('a', EnvioReclamacion.LongitudHuella), alta) : buzon;
            if (smtp)
            {
                envio.RegistrarEntrega("prueba@example.invalid", false);
                Registrar("EnvioReclamacion", envio.Id, "Modificado", hora, new { _entregados = new[] { "***" } });
            }
            else
                envio.RegistrarConversacion(Guid.Empty); // Buzón conectado sin hilo persistido.
            var id = Guid.NewGuid();
            envio.MarcarRegistrado(id);
            _contexto.EnviosReclamacion.Add(envio);
            Registrar("EnvioReclamacion", envio.Id, "Modificado", hora, new { ReclamacionDocumentalId = id });
            Registrar("ReclamacionDocumental", id, "Creado", hora, new { ClienteId = otroClienteEmpresarial });
        }

        async Task<MotivoAltaCentro> MotivoAsync()
        {
            await _contexto.SaveChangesAsync();
            var altas = await medicion.MedirAltasAsync(alta, mes.FinUtc, [_cliente], default);
            return altas.Single(a => a.Nombre == centro.Nombre).Motivo;
        }

        Registrar("Centro", centro.Id, "Creado", 0, new { centro.CreadoEnUtc });
        Registrar("Centro", centro.Id, "Modificado", 24, new { centro.EliminadoEnUtc });
        var salida = new { criterios = new { origen = "Reclamacion", envioReclamacionId = buzon.Id } };
        Registrar("Mensaje", Guid.Empty, RegistroAuditoria.AccionExportacion, 1, salida);
        Anotar(smtp: true, 4);
        (await MotivoAsync()).Should().Be(MotivoAltaCentro.ActividadDesconocida,
            "la anotación SMTP no acredita la salida pendiente del buzón conectado");

        Anotar(smtp: false, 2);
        (await MotivoAsync()).Should().Be(MotivoAltaCentro.SinActividad,
            "las dos reclamaciones corresponden a otro Cliente empresarial y solo una usó el buzón");
    }

    [Fact]
    public async Task Una_baja_de_enero_guardada_en_febrero_se_recupera_incluso_tras_restaurar()
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        var medicion = new MedicionMensualCuadroDireccion(new TenantActualPorAmbito(), _contexto, _contexto,
            _contexto, _contexto, _contexto, null!, auditoria: _contexto);
        var mes = new MesCuadroDireccion(2027, 1);
        var centro = await _contexto.Centros.SingleAsync();
        var alta = mes.InicioUtc.AddDays(1);
        var baja = mes.FinUtc.AddSeconds(-2);
        var guardado = mes.FinUtc.AddSeconds(2);
        _contexto.Entry(centro).Property(c => c.CreadoEnUtc).CurrentValue = alta;
        centro.MarcarComoEliminado(Guid.NewGuid());
        _contexto.Entry(centro).Property(c => c.EliminadoEnUtc).CurrentValue = baja;

        void Registrar(DateTime fecha, object datos, string? antes = null)
        {
            var registro = new RegistroAuditoria("Centro", centro.Id, antes is null ? "Creado" : "Modificado",
                antes, JsonSerializer.Serialize(datos), null, TipoActorAuditoria.Sistema);
            _contexto.Entry(registro).Property(r => r.FechaUtc).CurrentValue = fecha;
            _contexto.RegistrosAuditoria.Add(registro);
        }

        Registrar(alta, new { CreadoEnUtc = alta });
        Registrar(guardado, new { EliminadoEnUtc = baja }, "{}");
        await _contexto.SaveChangesAsync();
        var enero = await medicion.MedirAltasAsync(mes.InicioUtc, mes.FinUtc, [_cliente], default);
        enero.Single().Motivo.Should().Be(MotivoAltaCentro.SinActividad);

        centro.Restaurar();
        Registrar(guardado.AddDays(1), new { EstaEliminado = false, EliminadoEnUtc = (DateTime?)null }, "{}");
        await _contexto.SaveChangesAsync();
        var repetida = await medicion.MedirAltasAsync(mes.InicioUtc, mes.FinUtc, [_cliente], default);
        repetida.Should().BeEquivalentTo(enero);
        var febrero = new MesCuadroDireccion(2027, 2);
        var pendiente = await medicion.MedirAltasAsync(febrero.InicioUtc, febrero.FinUtc, [_cliente], default);
        pendiente.Single().AltaUtc.Should().Be(guardado.AddDays(1));
        pendiente.Single().Cobrable.Should().BeTrue();
    }

    [Theory]
    [InlineData(true, false, 1)]
    [InlineData(false, false, 2)]
    [InlineData(false, true, 3)]
    public async Task Solo_se_liquida_la_primera_alta_no_exenta_en_ambas_facturaciones(
        bool visitaEnEnero, bool segundaBajaSinActividad, int mesDeCobro)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        var actual = new TenantActualPorAmbito();
        var medicion = new MedicionMensualCuadroDireccion(actual, _contexto, _contexto, _contexto, _contexto,
            _contexto, null!, auditoria: _contexto, historialAltas: new HistorialAltasCentro(actual, _contexto));
        var lectura = new AltasCentroConCierre(actual, _contexto, medicion);
        var resumen = new ObtenerResumenFacturacionQueryHandler(_contexto, _contexto, _contexto, _contexto,
            _contexto, _contexto, _contexto, _contexto, new AlcanceDatosServiceFalso(), lectura);
        var centro = await _contexto.Centros.SingleAsync();
        var enero = new MesCuadroDireccion(2027, 1);
        var alta = enero.InicioUtc.AddDays(19);
        var tarifa = new TarifaOperadorCaeDto(_tenant, ConceptoTarifaOperadorCae.CentroNuevo, 25m, "EUR", true, alta);
        _contexto.TarifasCliente.Add(TarifaCliente.Crear(_cliente, ConceptoFacturable.AltaCentro, 25m, "EUR"));

        void Registrar(DateTime fecha, object datos, bool visita = false, bool cambio = false)
        {
            var registro = new RegistroAuditoria(visita ? "Visita" : "Centro", visita ? Guid.NewGuid() : centro.Id,
                cambio ? "Modificado" : "Creado", cambio ? "{}" : null, JsonSerializer.Serialize(datos), null, TipoActorAuditoria.Sistema);
            _contexto.Entry(registro).Property(r => r.FechaUtc).CurrentValue = fecha;
            _contexto.RegistrosAuditoria.Add(registro);
        }

        void Eliminar(DateTime fecha)
        {
            centro.MarcarComoEliminado(Guid.NewGuid());
            _contexto.Entry(centro).Property(c => c.EliminadoEnUtc).CurrentValue = fecha;
            Registrar(fecha, new { centro.EliminadoEnUtc, centro.EstaEliminado }, cambio: true);
        }

        void Restaurar(DateTime fecha)
        {
            centro.Restaurar();
            Registrar(fecha, new { centro.EliminadoEnUtc, centro.EstaEliminado }, cambio: true);
        }

        async Task<FotoCierreMensual> ComprobarAsync(int numero, DateTime instante, bool cerrar)
        {
            var mes = new MesCuadroDireccion(2027, numero);
            var esperado = numero == mesDeCobro ? 25m : 0m;
            var (medida, altas) = await medicion.MedirConAltasAsync(mes, mes.FinUtc, default, medirDocumental: false);
            medida.AltasCentros.Should().Be(numero == 1 ? 1 : 0);
            var consulta = new ObtenerResumenFacturacionQuery(_cliente, 2027, numero);
            var resultado = (await resumen.Handle(consulta, default))!;
            resultado.AltasParaCobro.Should().BeEquivalentTo(altas);
            resultado.Lineas.Single(l => l.Concepto == ConceptoFacturable.AltaCentro).Subtotal.Should().Be(esperado);
            var json = new FotoCierreMensual(medida, []) { AltasParaCobro = altas }.Serializar();
            if (cerrar)
            {
                _contexto.CierresMensualesTenantBeneficiario.Add(CierreMensualTenantBeneficiario.Crear(
                    2027, numero, json, false, mes.FinUtc.AddHours(1)));
                await _contexto.SaveChangesAsync();
                (await resumen.Handle(consulta, default))!.AltasParaCobro.Should().BeEquivalentTo(altas);
            }

            var foto = FotoCierreMensual.Leer(json);
            decimal Importe(IReadOnlyList<AltaCentroDelMes>? decisiones) =>
                ValoracionOperadorCae.Valorar(foto.Medicion, _tenant, [tarifa], mes.FinUtc, decisiones).Single().Importe;
            Importe(foto.AltasParaCobro).Should().Be(esperado);
            Importe(ValoracionOperadorCae.EnTramos(foto.AltasParaCobro, [new(mes.InicioUtc, instante)])).Should().Be(0);
            Importe(ValoracionOperadorCae.EnTramos(foto.AltasParaCobro, [new(instante, instante.AddMinutes(1))])).Should().Be(esperado);
            return foto;
        }

        _contexto.Entry(centro).Property(c => c.CreadoEnUtc).CurrentValue = alta;
        Registrar(alta, new { centro.CreadoEnUtc });
        if (visitaEnEnero) Registrar(alta.AddDays(1), new { CentroId = centro.Id }, visita: true);
        Eliminar(alta.AddDays(3));
        await _contexto.SaveChangesAsync();
        var cerrada = await ComprobarAsync(1, alta, cerrar: true);

        // Una Visita registrada fuera de plazo no puede cambiar la decisión guardada.
        if (!visitaEnEnero) Registrar(alta.AddDays(1), new { CentroId = centro.Id }, visita: true);
        var febrero = enero.FinUtc.AddDays(2);
        Restaurar(febrero);
        if (segundaBajaSinActividad)
            Eliminar(febrero.AddDays(2));
        else
            Registrar(febrero.AddDays(1), new { CentroId = centro.Id }, visita: true);
        await _contexto.SaveChangesAsync();
        (await lectura.LeerAsync(enero.InicioUtc, enero.FinUtc, [_cliente], default)).Should().BeEquivalentTo(cerrada.AltasParaCobro);
        (await lectura.LeerAsync(enero.FinUtc, febrero.AddSeconds(-1), [_cliente], default)).Should().BeEmpty();
        var segunda = await ComprobarAsync(2, febrero, cerrar: true);
        if (segundaBajaSinActividad)
            segunda.AltasParaCobro!.Single().Motivo.Should().Be(MotivoAltaCentro.SinActividad);

        var marzo = new MesCuadroDireccion(2027, 3).InicioUtc.AddDays(3);
        if (!segundaBajaSinActividad) Eliminar(marzo.AddDays(-1));
        Restaurar(marzo);
        await _contexto.SaveChangesAsync();
        var tercera = await ComprobarAsync(3, marzo, cerrar: false);
        await ComprobarAsync(4, marzo.AddMonths(1), cerrar: false);
        var serie = await medicion.MedirMesesAsync([
            new MesAMedir(new MesCuadroDireccion(2027, 2), new MesCuadroDireccion(2027, 2).FinUtc),
            new MesAMedir(new MesCuadroDireccion(2027, 3), new MesCuadroDireccion(2027, 3).FinUtc),
        ], default, medirDocumental: false);
        serie[0].AltasParaCobro.Should().BeEquivalentTo(segunda.AltasParaCobro);
        serie[1].AltasParaCobro.Should().BeEquivalentTo(tercera.AltasParaCobro);

        if (mesDeCobro == 2)
        {
            // Ahora enero contiene la Visita tardía. Ni la reapertura ni el recierre pueden
            // duplicar el alta ya liquidada en febrero, cuya foto permanece intacta.
            var eneroGuardado = await _contexto.CierresMensualesTenantBeneficiario.SingleAsync(c => c.Mes == 1);
            var febreroGuardado = await _contexto.CierresMensualesTenantBeneficiario.SingleAsync(c => c.Mes == 2);
            // PostgreSQL reordena el JSON al guardarlo: comparar siempre lo leído de la tabla.
            await _contexto.Entry(febreroGuardado).ReloadAsync();
            var fotoFebrero = febreroGuardado.FotoJson;
            eneroGuardado.Reabrir("Revisar la Visita tardía", marzo);
            await _contexto.SaveChangesAsync();
            var revision = await ComprobarAsync(1, alta, cerrar: false);
            eneroGuardado.Recerrar(revision.Serializar(), marzo.AddMonths(1));
            await _contexto.SaveChangesAsync();
            (await lectura.LeerAsync(enero.InicioUtc, enero.FinUtc, [_cliente], default))!
                .Count(a => a.Cobrable).Should().Be(0);
            await _contexto.Entry(febreroGuardado).ReloadAsync();
            febreroGuardado.FotoJson.Should().Be(fotoFebrero);
            (await lectura.LeerAsync(enero.FinUtc, marzo, [_cliente], default))!.Single().Cobrable.Should().BeTrue();

            febreroGuardado.Reabrir("Revisar el alta tras recerrar enero", marzo.AddMonths(1));
            await _contexto.SaveChangesAsync();
            var revisionFebrero = await ComprobarAsync(2, febrero, cerrar: false);
            febreroGuardado.Recerrar(revisionFebrero.Serializar(), marzo.AddMonths(2));
            await _contexto.SaveChangesAsync();
            revision.AltasParaCobro.Should().Equal(cerrada.AltasParaCobro!);
            (await lectura.LeerAsync(enero.FinUtc, marzo, [_cliente], default)).Should().Equal(segunda.AltasParaCobro!);
        }
    }

    [Fact]
    public async Task La_via_persistida_separa_la_cuota_del_crecimiento_y_respeta_el_cierre_anterior()
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        var actual = new TenantActualPorAmbito();
        var medicion = new MedicionMensualCuadroDireccion(actual, _contexto, _contexto, _contexto,
            _contexto, _contexto, null!, empresasContext: _contexto, auditoria: _contexto);
        var lectura = new AltasCentroConCierre(actual, _contexto, medicion);
        var resumen = new ObtenerResumenFacturacionQueryHandler(_contexto, _contexto, _contexto, _contexto,
            _contexto, _contexto, _contexto, _contexto, new AlcanceDatosServiceFalso(), lectura);
        var catalogo = new ObtenerCatalogoKpisQueryHandler(
            _contexto, _contexto, null!, _contexto, _contexto, new AlcanceDatosServiceFalso(), null!,
            _contexto, _contexto, _contexto, _contexto, _contexto, _contexto, altasCentro: lectura);
        var mes = new MesCuadroDireccion(2027, 1);
        var alta = mes.InicioUtc.AddDays(2);
        var existente = await _contexto.Centros.SingleAsync();
        _contexto.Entry(existente).Property(c => c.CreadoEnUtc).CurrentValue = mes.InicioUtc.AddMonths(-2);
        _contexto.TarifasCliente.Add(TarifaCliente.Crear(_cliente, ConceptoFacturable.AltaCentro, 25m, "EUR"));

        // La misma pareja de Empresas en todas las vías, incluso en la fila que dejó la versión anterior.
        Centro Crear(string nombre, ViaAltaCentro via, DateTime fecha)
        {
            var centro = new Centro(via, _cliente, _cliente, nombre);
            _contexto.Centros.Add(centro);
            _contexto.Entry(centro).Property(c => c.CreadoEnUtc).CurrentValue = fecha;
            return centro;
        }

        Crear("Diciembre", ViaAltaCentro.PropioInbound, mes.InicioUtc.AddHours(-1));
        var propio = Crear("Nave propia", ViaAltaCentro.PropioInbound, alta);
        Crear("Nave Outbound", ViaAltaCentro.Outbound, alta);
        var anterior = Crear("Nave anterior", ViaAltaCentro.Outbound, alta.AddDays(1));
        _contexto.Entry(anterior).Property(c => c.ViaAlta).CurrentValue = null;
        await _contexto.SaveChangesAsync();
        _contexto.ChangeTracker.Clear();

        var recargado = await _contexto.Centros.SingleAsync(c => c.Id == propio.Id);
        recargado.ViaAlta.Should().Be(ViaAltaCentro.PropioInbound);
        recargado.MarcarComoEliminado(Guid.NewGuid());
        await _contexto.SaveChangesAsync();
        recargado.Restaurar();
        await _contexto.SaveChangesAsync();
        _contexto.ChangeTracker.Clear();
        (await _contexto.Centros.SingleAsync(c => c.Id == propio.Id)).ViaAlta.Should().Be(ViaAltaCentro.PropioInbound);
        (await _contexto.Centros.SingleAsync(c => c.Id == anterior.Id)).ViaAlta.Should().BeNull();

        var diciembre = new MesCuadroDireccion(2026, 12);
        var serie = await medicion.MedirMesesAsync([
            new MesAMedir(diciembre, diciembre.FinUtc), new MesAMedir(mes, mes.FinUtc),
        ], default, medirDocumental: false);
        serie[0].AltasParaCobro.Should().BeNull();
        serie[0].Medida.AltasCentros.Should().Be(1);
        var (medida, altas) = serie[1];
        medida.AltasCentros.Should().Be(3);
        medida.CentrosNuevosPorCliente!.Single().Centros.Should().Be(3);
        altas!.Select(a => a.Nombre).Should().BeEquivalentTo(new[] { "Nave Outbound", "Nave anterior" });
        var tarifa = new TarifaOperadorCaeDto(_tenant, ConceptoTarifaOperadorCae.CentroNuevo, 25m, "EUR", true, alta);
        decimal Cuota(IReadOnlyList<AltaCentroDelMes>? decisiones) =>
            ValoracionOperadorCae.Valorar(medida, _tenant, [tarifa], mes.FinUtc, decisiones).Single().Importe;
        Cuota(altas).Should().Be(50m);
        Cuota(ValoracionOperadorCae.EnTramos(altas, [new(alta, alta.AddDays(1))])).Should().Be(25m);

        var consulta = new ObtenerResumenFacturacionQuery(_cliente, 2027, 1);
        var enero = PeriodoKpi.DeFechas(new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 31));
        async Task ComprobarAsync(decimal esperado)
        {
            var resultado = (await resumen.Handle(consulta, default))!;
            resultado.Lineas.Single(l => l.Concepto == ConceptoFacturable.AltaCentro).Subtotal.Should().Be(esperado);
            (await catalogo.CalcularFacturacionEstimadaAsync(enero, default)).Should().Be(esperado);
        }

        await ComprobarAsync(50m);
        // Un cierre anterior que incluyó el Centro de Trabajo propio conserva su decisión.
        var foto = new FotoCierreMensual(medida, [])
        {
            AltasParaCobro = [.. altas!, new AltaCentroDelMes(_cliente, propio.Nombre, alta, MotivoAltaCentro.Ordinaria)],
        };
        _contexto.CierresMensualesTenantBeneficiario.Add(CierreMensualTenantBeneficiario.Crear(
            2027, 1, foto.Serializar(), false, mes.FinUtc.AddHours(1)));
        await _contexto.SaveChangesAsync();
        await ComprobarAsync(75m);
        Cuota(await lectura.LeerAsync(mes.InicioUtc, mes.FinUtc, [_cliente], default)).Should().Be(75m);
    }

    [Fact]
    public async Task El_resumen_y_el_cierre_comparten_las_altas_sin_mezclar_Tenants()
    {
        var otro = new Tenant("Otro Tenant propietario");
        _contexto.Tenants.Add(otro);
        await _contexto.SaveChangesAsync();
        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        var tenantActual = new TenantActualPorAmbito();
        var medicion = new MedicionMensualCuadroDireccion(tenantActual, _contexto, _contexto, _contexto,
            _contexto, _contexto, null!, auditoria: _contexto);
        var lectura = new AltasCentroConCierre(tenantActual, _contexto, medicion);
        var mes = new MesCuadroDireccion(2027, 1);
        var alta = mes.InicioUtc;
        var baja = alta.AddDays(4);
        var existente = await _contexto.Centros.SingleAsync();
        _contexto.Entry(existente).Property(c => c.CreadoEnUtc).CurrentValue = alta.AddDays(-1);
        _contexto.TarifasCliente.Add(TarifaCliente.Crear(_cliente, ConceptoFacturable.AltaCentro, 25m, "EUR"));

        void Registrar(string tipo, Guid id, DateTime fecha, object datos, string? antes = null)
        {
            var registro = new RegistroAuditoria(tipo, id, antes is null ? "Creado" : "Modificado",
                antes, JsonSerializer.Serialize(datos), null, TipoActorAuditoria.Sistema);
            _contexto.Entry(registro).Property(r => r.FechaUtc).CurrentValue = fecha;
            _contexto.RegistrosAuditoria.Add(registro);
        }

        Centro Crear(string nombre, DateTime fin, bool historial = true)
        {
            var centro = new Centro(_cliente, existente.EmpresaId, nombre);
            centro.MarcarComoEliminado(Guid.NewGuid());
            _contexto.Entry(centro).Property(c => c.CreadoEnUtc).CurrentValue = alta;
            _contexto.Entry(centro).Property(c => c.EliminadoEnUtc).CurrentValue = fin;
            _contexto.Centros.Add(centro);
            if (historial)
            {
                Registrar("Centro", centro.Id, alta, new { centro.CreadoEnUtc });
                Registrar("Centro", centro.Id, fin, new { centro.EliminadoEnUtc }, "{}");
            }
            return centro;
        }

        var vacio = Crear("Sin uso", baja);
        var usado = Crear("Con Visita borrada", baja);
        Crear("Sin historial", baja, false);
        Crear("Baja posterior", mes.FinUtc);
        var visita = Guid.NewGuid();
        Registrar("Visita", visita, alta.AddHours(1), new { CentroId = usado.Id });
        Registrar("Visita", visita, alta.AddHours(2), new { EstaEliminado = true }, "{}");
        // Trabajo de enero en otro Centro de Trabajo. Solo diciembre identifica el Proyecto y el canal.
        // La tarifa de «Sin uso» debe seguir siendo cero aunque se consulte enero por separado.
        var proyectoAnterior = Guid.NewGuid();
        var canalAnterior = Guid.NewGuid();
        var acreditacionAnterior = Guid.NewGuid();
        Registrar("Proyecto", proyectoAnterior, alta.AddDays(-1), new { CentroId = existente.Id });
        Registrar("ProyectoTecnico", Guid.NewGuid(), alta.AddHours(1), new { ProyectoId = proyectoAnterior });
        Registrar("CanalGestionDocumental", canalAnterior, alta.AddDays(-1), new { CentroId = existente.Id });
        Registrar("AcreditacionDocumentoPlataforma", acreditacionAnterior, alta.AddDays(-1),
            new { CanalGestionDocumentalId = canalAnterior, Estado = 0 });
        Registrar("AcreditacionDocumentoPlataforma", acreditacionAnterior, alta.AddHours(1), new { Estado = 1 }, "{}");
        await _contexto.SaveChangesAsync();
        using (AmbitoTenantExplicito.Establecer(otro.Id))
        {
            Registrar("Visita", Guid.NewGuid(), alta.AddHours(2), new { CentroId = vacio.Id });
            await _contexto.SaveChangesAsync();
            (await medicion.MedirAltasAsync(alta, mes.FinUtc, [_cliente], default)).Should().BeEmpty();
        }

        var resumen = new ObtenerResumenFacturacionQueryHandler(_contexto, _contexto, _contexto, _contexto,
            _contexto, _contexto, _contexto, _contexto, new AlcanceDatosServiceFalso(), lectura);
        var consulta = new ObtenerResumenFacturacionQuery(_cliente, 2027, 1);
        var catalogo = new ObtenerCatalogoKpisQueryHandler(
            _contexto, _contexto, null!, _contexto, _contexto, new AlcanceDatosServiceFalso(), null!,
            _contexto, _contexto, _contexto, _contexto, _contexto, _contexto, altasCentro: lectura);
        var enero = PeriodoKpi.DeFechas(new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 31));
        var resultado = (await resumen.Handle(consulta, default))!;
        resultado.Lineas.Single(l => l.Concepto == ConceptoFacturable.AltaCentro).Subtotal.Should().Be(75m);
        (await catalogo.CalcularFacturacionEstimadaAsync(enero, default)).Should().Be(75m,
            "la estimación incluye las tres altas cobrables aunque los Centros ya estén de baja");
        resultado.AltasParaCobro!.Single(a => a.Nombre == "Sin uso").Motivo.Should().Be(MotivoAltaCentro.SinActividad);
        resultado.AltasParaCobro!.Single(a => a.Nombre == "Con Visita borrada").Motivo.Should().Be(MotivoAltaCentro.ConActividad);
        resultado.AltasParaCobro!.Single(a => a.Nombre == "Sin historial").Motivo.Should().Be(MotivoAltaCentro.ActividadDesconocida);
        resultado.AltasParaCobro!.Single(a => a.Nombre == "Baja posterior").Motivo.Should().Be(MotivoAltaCentro.Ordinaria);
        (await lectura.LeerAsync(alta, mes.FinUtc, [Guid.NewGuid()], default)).Should().BeEmpty();

        var (medida, altas) = await medicion.MedirConAltasAsync(mes, mes.FinUtc, default, medirDocumental: false);
        medida.AltasCentros.Should().Be(4);
        _contexto.CierresMensualesTenantBeneficiario.Add(CierreMensualTenantBeneficiario.Crear(
            2027, 1, new FotoCierreMensual(medida, []) { AltasParaCobro = altas }.Serializar(), false, mes.FinUtc.AddHours(1)));
        await _contexto.SaveChangesAsync();
        Registrar("Visita", Guid.NewGuid(), alta.AddHours(3), new { CentroId = vacio.Id });
        await _contexto.SaveChangesAsync();
        (await medicion.MedirAltasAsync(alta, mes.FinUtc, [_cliente], default)).Count(a => a.Cobrable).Should().Be(4);
        (await resumen.Handle(consulta, default))!.AltasParaCobro.Should().BeEquivalentTo(resultado.AltasParaCobro);
        (await catalogo.CalcularFacturacionEstimadaAsync(enero, default)).Should().Be(75m,
            "la actividad añadida tras el cierre no puede convertir tres altas cobrables en cuatro");
        (await lectura.LeerAsync(alta, mes.FinUtc, [Guid.NewGuid()], default)).Should().BeEmpty();
    }

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    public async Task DisposeAsync()
    {
        await _contexto.DisposeAsync();
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
    }

    [Fact]
    public async Task La_pantalla_de_facturacion_solo_cuenta_la_obra()
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        var handler = new ObtenerResumenFacturacionQueryHandler(_contexto, _contexto, _contexto, _contexto, _contexto, _contexto, _contexto, _contexto, new AlcanceDatosServiceFalso());

        var resumen = await handler.Handle(new ObtenerResumenFacturacionQuery(_cliente, 2026, 3), CancellationToken.None);

        resumen!.Lineas.Single(l => l.Concepto == ConceptoFacturable.TecnicoAsignadoProyecto).Unidades.Should().Be(1);
        resumen.Lineas.Single(l => l.Concepto == ConceptoFacturable.DiaProyectoAbierto).Unidades.Should().Be(11, "del 10 al 20 de marzo; el evento no suma");
    }

    /// <summary>Las dos consultas deben cobrar en PostgreSQL solo a los técnicos que estuvieron al menos un día en la obra.</summary>
    [Fact]
    public async Task Desde_enero_de_2027_no_cuenta_quien_se_fue_el_dia_uno_ni_quien_entraba_tras_el_cierre()
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        var plantilla = await _contexto.Trabajadores.FirstAsync();
        var centro = await _contexto.Centros.SingleAsync();
        var abierta = Proyecto.Crear(_cliente, centro.Id, "Cubierta", new DateOnly(2026, 11, 5), null, null);
        var cerrada = Proyecto.Crear(_cliente, centro.Id, "Fachada", new DateOnly(2026, 11, 5), null, null);
        cerrada.Cerrar(new DateOnly(2027, 1, 10));
        _contexto.Proyectos.AddRange(abierta, cerrada);
        string[] documentos = ["00000001R", "00000002W", "00000003A", "00000004G", "00000005M", "00000006Y"];
        var trabajadores = documentos.Select(dni => Trabajador.DeEmpresa(plantilla.EmpresaId!.Value, "Nombre", dni, dni)).ToList();
        _contexto.Trabajadores.AddRange(trabajadores);
        _contexto.TarifasCliente.Add(TarifaCliente.Crear(_cliente, ConceptoFacturable.TrabajadorActivo, 7m, "EUR"));
        await _contexto.SaveChangesAsync();

        var sinEmpezar = new ProyectoTecnico(abierta.Id, trabajadores[0].Id, new DateOnly(2027, 1, 20));
        sinEmpezar.DarDeBajaPorEliminacion(new DateOnly(2027, 1, 5));
        var bajaElDiaUno = new ProyectoTecnico(abierta.Id, trabajadores[1].Id, new DateOnly(2026, 11, 5));
        bajaElDiaUno.DarDeBaja(new DateOnly(2027, 1, 1));
        var unDia = new ProyectoTecnico(abierta.Id, trabajadores[2].Id, new DateOnly(2027, 1, 20));
        unDia.DarDeBaja(new DateOnly(2027, 1, 21));
        var trasElCierre = new ProyectoTecnico(cerrada.Id, trabajadores[3].Id, new DateOnly(2027, 1, 20));
        trasElCierre.DarDeBajaPorCierre(new DateOnly(2027, 1, 10), MotivoBajaProyectoTecnico.CierreDelProyecto);
        var elDiaDelCierre = new ProyectoTecnico(cerrada.Id, trabajadores[4].Id, new DateOnly(2027, 1, 10));
        elDiaDelCierre.DarDeBajaPorCierre(new DateOnly(2027, 1, 10), MotivoBajaProyectoTecnico.CierreDelProyecto);
        var mismoDia = new ProyectoTecnico(abierta.Id, trabajadores[5].Id, new DateOnly(2027, 1, 20));
        mismoDia.DarDeBaja(mismoDia.FechaAlta);
        _contexto.ProyectosTecnicos.AddRange(sinEmpezar, bajaElDiaUno, unDia, trasElCierre, elDiaDelCierre, mismoDia);
        var asignacionSinEmpezar = new Asignacion(trabajadores[0].Id, centro.Id, new DateOnly(2027, 1, 20));
        asignacionSinEmpezar.CerrarPorAmbitoEliminado(new DateOnly(2027, 1, 5));
        _contexto.Asignaciones.AddRange(asignacionSinEmpezar, new Asignacion(trabajadores[1].Id, centro.Id, new DateOnly(2027, 1, 20)));
        await _contexto.SaveChangesAsync();
        var resumenHandler = new ObtenerResumenFacturacionQueryHandler(_contexto, _contexto, _contexto, _contexto, _contexto, _contexto, _contexto, _contexto, new AlcanceDatosServiceFalso());
        var estimacionHandler = new ObtenerCatalogoKpisQueryHandler(
            _contexto, _contexto, null!, _contexto, _contexto, new AlcanceDatosServiceFalso(), null!,
            _contexto, _contexto, _contexto, _contexto, _contexto, _contexto);

        var resumen = await resumenHandler.Handle(new ObtenerResumenFacturacionQuery(_cliente, 2027, 1), CancellationToken.None);
        var estimacion = await estimacionHandler.CalcularFacturacionEstimadaAsync(
            PeriodoKpi.DeFechas(new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 31)), CancellationToken.None);

        resumen!.Lineas.Single(l => l.Concepto == ConceptoFacturable.TecnicoAsignadoProyecto).Unidades.Should().Be(1,
            "solo cuenta el técnico del 20 al 21, ya que el alta y la baja del mismo día tampoco se cobran por cierre de obra");
        resumen.Lineas.Single(l => l.Concepto == ConceptoFacturable.TrabajadorActivo).Unidades.Should().Be(2);
        estimacion.Should().Be(resumen.TotalesPorMoneda.Single().Total, "las dos cuentas salen de la misma regla");
    }

    [Fact]
    public async Task La_estimacion_de_KPI_solo_suma_la_obra()
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        var handler = new ObtenerCatalogoKpisQueryHandler(
            _contexto, _contexto, null!, _contexto, _contexto, new AlcanceDatosServiceFalso(), null!,
            _contexto, _contexto, _contexto, _contexto, _contexto, _contexto);

        var estimacion = await handler.CalcularFacturacionEstimadaAsync(
            PeriodoKpi.DeFechas(new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31)), CancellationToken.None);

        estimacion.Should().Be(100m + 11 * 1m, "un técnico y 11 días, los de la obra; el evento no suma");
    }
}
