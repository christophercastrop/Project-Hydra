using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ControlAcceso.Queries.ObtenerCentrosDeControlAccesoDeUsuario;
using CaeManager.Application.Inbound.ControlAcceso.Queries.ObtenerMisCentrosDeControlAcceso;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.ControlAcceso;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.EstadoMaterializado;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AccesoFisico;

/// <summary>
/// La comprobación de una credencial en portería (<see cref="ComprobarCredencialQueryHandler"/>) bajo <c>cae_app_runtime</c> con
/// contexto firmado y el handler resuelto del contenedor de producción (AddApplication + AddInfrastructure). Lo que se prueba
/// aquí, y no en Application: que el <see cref="ILectorUltimoRegistroAcceso"/> registrado lee la bitácora bajo RLS en el mismo
/// <see cref="CaeManagerDbContext"/> con ámbito en el que el repositorio de las lecturas auditadas guarda la traza de O0-1, y que
/// esa lectura no deja cambios pendientes: si los dejara, el repositorio fallaría cerrado y la comprobación no llegaría a la
/// portería. Del contenedor solo se sustituyen la persona de la sesión, el Tenant actual, el actor de auditoría, el alcance de
/// datos y el firmante (la firma se prueba en AF-05a).
/// </summary>
public class ComprobarCredencialBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tceX = new("Tenant TCE X");
    private readonly Tenant _tecT = new("Tenant TEC T");
    private readonly Guid _gestor = Guid.NewGuid();
    private readonly Guid _portero = Guid.NewGuid();
    private readonly Guid _trabajador = Guid.NewGuid();
    private RegistroAcceso.LugarRegistroAcceso _asignado = null!;
    private CredencialAcceso _credencial = null!;

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tceX.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tceX, _tecT);
            await contexto.SaveChangesAsync();
        }

        _asignado = await SembrarCentroAsync("Nave logística norte");

        await using (var contexto = Contexto(_tceX.Id, _gestor, Roles.GestorCae))
        {
            _credencial = CredencialAcceso.Emitir(
                new CredencialAcceso.Sujeto(_tecT.Id, _trabajador, "Ana Pérez", "12345678Z"), _gestor, DateTime.UtcNow, serieAnterior: null);
            contexto.CredencialesAcceso.Add(_credencial);
            contexto.UsuariosControlAccesoCentro.Add(new UsuarioControlAccesoCentro(_portero, _asignado.CentroId));
            await contexto.SaveChangesAsync();
        }
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Tras_la_baja_el_Centro_asignado_solo_admite_la_salida_y_desaparece_al_cerrar_la_ultima_entrada()
    {
        var id = _asignado.CentroId;
        await using (var porteria = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
        {
            porteria.RegistrosAcceso.Add(Entrada(_asignado, Guid.NewGuid()));
            await porteria.SaveChangesAsync();
        }

        await using var servicios = ComponerAplicacion();
        await using var ambito = servicios.CreateAsyncScope();
        var proveedor = ambito.ServiceProvider;
        var lista = proveedor.GetRequiredService<IRequestHandler<ObtenerMisCentrosDeControlAccesoQuery, IReadOnlyList<CentroDeControlAccesoDto>>>();
        var comprobar = proveedor.GetRequiredService<IRequestHandler<ComprobarCredencialQuery, Result<ComprobacionCredencialDto>>>();
        var entrar = proveedor.GetRequiredService<IRequestHandler<RegistrarEntradaCommand, Result<RegistroAccesoDto>>>();
        var salir = proveedor.GetRequiredService<IRequestHandler<RegistrarSalidaCommand, Result<RegistroAccesoDto>>>();
        (await lista.Handle(new(), default)).Should().ContainSingle().Which.SoloSalida.Should().BeFalse();

        await using (var contexto = Contexto(_tceX.Id, _gestor, Roles.GestorCae))
            await DarDeBajaAsync(contexto);

        (await lista.Handle(new(), default)).Should().ContainSingle().Which.Should().Be(
            new CentroDeControlAccesoDto(id, "Nave logística norte") { SoloSalida = true });
        var consulta = new ComprobarCredencialQuery("token", id);
        var resultado = await comprobar.Handle(consulta, default);
        resultado.EsExitoso.Should().BeTrue(resultado.Error.Codigo);
        resultado.Valor.Should().BeEquivalentTo(ComprobacionCredencialDto.SoloSalidaDe("Ana Pérez", "12345678Z", resultado.Valor.EntradaAbiertaId!.Value));
        (await entrar.Handle(new("token", id, Guid.NewGuid()), default)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        (await salir.Handle(new("token", id, Guid.NewGuid(), resultado.Valor.EntradaAbiertaId!.Value), default)).EsExitoso.Should().BeTrue();

        (await lista.Handle(new(), default)).Should().BeEmpty();
        (await comprobar.Handle(consulta, default)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        await using var control = Contexto(_tceX.Id);
        (await control.RegistrosAcceso.OrderBy(r => r.OcurridoEnUtc).Select(r => r.Tipo).ToListAsync())
            .Should().Equal(TipoRegistroAcceso.Entrada, TipoRegistroAcceso.Salida);
        (await control.RegistrosAuditoria.CountAsync(r => r.EntidadTipo == RegistroAuditoria.EntidadTipoComprobacionCredencial
            && r.EntidadId == id)).Should().Be(1);
    }

    [Fact]
    public async Task La_lista_de_quien_esta_dentro_es_la_del_Centro_asignado_en_el_Tenant_activo()
    {
        var sinAsignar = await SembrarCentroAsync("Nave logística sur");
        var tceY = new Tenant("Tenant TCE Y");
        await using (var contexto = Contexto(_tceX.Id))
        {
            contexto.Tenants.Add(tceY);
            await contexto.SaveChangesAsync();
        }
        var ajeno = await SembrarCentroAsync("Nave de Y", tceY.Id);
        CredencialAcceso credencialDeY;
        await using (var contexto = Contexto(tceY.Id))
        {
            credencialDeY = CredencialAcceso.Emitir(
                new CredencialAcceso.Sujeto(_tecT.Id, Guid.NewGuid(), "Persona de Y", "12345678Z"), _gestor, DateTime.UtcNow, serieAnterior: null);
            contexto.CredencialesAcceso.Add(credencialDeY);
            // Ni una fila de asignación en otro Tenant abre su Centro desde el Tenant activo.
            contexto.UsuariosControlAccesoCentro.Add(new UsuarioControlAccesoCentro(_portero, ajeno.CentroId));
            await contexto.SaveChangesAsync();
        }

        await SembrarEntradaAsync(_tceX.Id, _asignado, _credencial, "Persona del Centro asignado");
        await SembrarEntradaAsync(_tceX.Id, sinAsignar, _credencial, "Persona del otro Centro");
        await SembrarEntradaAsync(tceY.Id, ajeno, credencialDeY, "Persona de Y");

        await using var servicios = ComponerAplicacion();
        await using var ambito = servicios.CreateAsyncScope();
        var lista = ambito.ServiceProvider.GetRequiredService<IRequestHandler<ObtenerPresentesAhoraEnPorteriaQuery, PresentesAhoraDto>>();

        var propia = await lista.Handle(new(_asignado.CentroId), default);
        propia.Centro.Should().Be("Nave logística norte");
        propia.Total.Should().Be(1);
        var presente = propia.Presentes.Should().ContainSingle().Which;
        presente.Trabajador.Should().Be("Persona del Centro asignado");
        presente.EmpresaContratista.Should().Be("Montajes Moncayo S.L.");
        presente.EntradaParaSalidaManualId.Should().NotBeNull();

        foreach (var centro in new[] { sinAsignar.CentroId, ajeno.CentroId })
            (await lista.Handle(new(centro), default)).Should().BeEquivalentTo(PresentesAhoraDto.Vacio(centro));

        async Task SembrarEntradaAsync(Guid tenantId, RegistroAcceso.LugarRegistroAcceso lugar, CredencialAcceso credencial, string nombre)
        {
            await using var contexto = Contexto(tenantId);
            var ahora = DateTime.UtcNow.AddMinutes(-30);
            contexto.RegistrosAcceso.Add(RegistroAcceso.Registrar(
                TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb, lugar,
                new RegistroAcceso.Sujeto(credencial.Id, _tecT.Id, credencial.TrabajadorOrigenId, nombre),
                VeredictoRegistroAcceso.Autorizado, ahora, ahora, _portero, null, Guid.NewGuid()));
            await contexto.SaveChangesAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_Centro_de_baja_solo_aparece_si_la_entrada_sigue_abierta(bool conSalidaCorregida)
    {
        await using (var datos = Contexto(_tceX.Id))
        {
            var ahora = DateTime.UtcNow;
            var operacion = AsignacionOperacion.Raiz(_tceX.Id, ServicioCae.Outbound, ahora, ahora);
            datos.AsignacionesOperacion.Add(operacion);
            datos.AsignacionesCartera.Add(AsignacionCartera.Interna(
                operacion, _gestor, AmbitoAsignacion.Universal, ahora, null, ahora));
            await datos.SaveChangesAsync();
        }

        await using (var porteria = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
        {
            var entrada = Entrada(_asignado, Guid.NewGuid());
            porteria.RegistrosAcceso.Add(entrada);
            await porteria.SaveChangesAsync();

            if (conSalidaCorregida)
            {
                var horaRecibida = entrada.OcurridoEnUtc.AddMinutes(-1);
                var sujeto = new RegistroAcceso.Sujeto(_credencial.Id, _tecT.Id, _trabajador, "Ana Pérez");
                var salida = RegistroAcceso.RegistrarSalida(entrada, MedioRegistroAcceso.PorteriaWeb, sujeto,
                    VeredictoRegistroAcceso.Autorizado, horaRecibida, horaRecibida, _portero, null, Guid.NewGuid());
                salida.OcurridoEnUtc.Should().Be(entrada.OcurridoEnUtc);
                salida.HoraCorregida.Should().BeTrue();
                salida.RegistradoEnUtc.Should().BeBefore(entrada.RegistradoEnUtc);
                porteria.RegistrosAcceso.Add(salida);
                await porteria.SaveChangesAsync();
            }
        }

        await using (var gestion = Contexto(_tceX.Id, _gestor, Roles.GestorCae))
            await DarDeBajaAsync(gestion);

        await using var lectura = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        var centros = await new UsuarioControlAccesoCentroRepository(lectura)
            .CentrosDeBajaConEntradasAbiertasAsync([_asignado.CentroId]);
        if (conSalidaCorregida)
            centros.Should().NotContainKey(_asignado.CentroId);
        else
            centros.Should().ContainKey(_asignado.CentroId);

        // Ambos pueden retirar la asignación. La cartera universal mantiene el filtro por contrato en la bitácora.
        await ComprobarAvisoAsync(Guid.NewGuid(), Roles.Administrador, esperaAviso: !conSalidaCorregida);
        await ComprobarAvisoAsync(_gestor, Roles.GestorCae, esperaAviso: false);

        async Task ComprobarAvisoAsync(Guid usuarioId, string rol, bool esperaAviso)
        {
            var actor = new CurrentUserServiceFalso(usuarioId, rol, _tceX.Id, papel: PapelActivo.TenantDeOrigen);
            var tenant = new TenantActualAmbiental { TenantId = _tceX.Id };
            await using var contexto = Contexto(tenant, actor);
            var cartera = new AlcanceDatosService(contexto, actor, tenant, new SesionPrivilegiadaAusente());
            var autorizacion = new AutorizacionInbound(actor);
            (await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, default)).Should().BeTrue();
            (await cartera.AlcanzaElTenantEnteroAsync()).Should().BeTrue();
            if (rol == Roles.GestorCae)
                (await cartera.ClientesEmpresarialesVisiblesAsync()).Should().NotBeNullOrEmpty();
            else
                (await cartera.ClientesEmpresarialesVisiblesAsync()).Should().BeNull();

            var consulta = new ObtenerCentrosDeControlAccesoDeUsuarioQueryHandler(
                new UsuarioControlAccesoCentroRepository(contexto), contexto, cartera, autorizacion);
            var asignado = (await consulta.Handle(new(_portero), default)).Should().ContainSingle().Which;
            asignado.CentroId.Should().Be(_asignado.CentroId);
            asignado.SoloSalida.Should().BeTrue();
            asignado.HayEntradasAbiertas.Should().Be(esperaAviso, "el rol es {0}", rol);
        }
    }

    [Fact]
    public async Task El_reintento_de_una_baja_ya_preparada_conserva_el_fallo_original_y_no_confirma_un_lote_vacio()
    {
        await using var contexto = Contexto(_tceX.Id, _gestor, Roles.GestorCae, reintentar: true);
        var centro = await contexto.Centros.SingleAsync(c => c.Id == _asignado.CentroId);
        centro.MarcarComoEliminado(_gestor);
        var original = new PostgresException("Fallo transitorio", "ERROR", "ERROR", PostgresErrorCodes.SerializationFailure);
        var guardados = 0;

        var fallo = await FluentActions.Awaiting(() => new CentroRepository(contexto).GuardarBajasAsync([centro.Id], async ct =>
        {
            guardados++;
            await contexto.SaveChangesAsync(ct);
            if (guardados == 1)
                throw original;
        }, default)).Should().ThrowAsync<InvalidOperationException>();

        fallo.Which.InnerException.Should().BeSameAs(original);
        guardados.Should().Be(1);
        await using var control = Contexto(_tceX.Id);
        (await control.Centros.AnyAsync(c => c.Id == centro.Id && !c.EstaEliminado)).Should().BeTrue();
    }

    [Fact]
    public async Task La_baja_bloquea_el_guardado_de_entradas_y_al_confirmarse_invalida_la_entrada_ya_preparada()
    {
        await using var porteria = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        var registros = new RegistroAccesoRepository(porteria);
        (await porteria.Centros.AnyAsync(c => c.Id == _asignado.CentroId)).Should().BeTrue();
        registros.Agregar(Entrada(_asignado, Guid.NewGuid()));

        await using var gestion = Contexto(_tceX.Id, _gestor, Roles.GestorCae);
        await using var baja = await gestion.Database.BeginTransactionAsync();
        await DarDeBajaAsync(gestion);

        // Mientras la baja no se ha confirmado, otra conexión aún ve el Centro vigente, pero no puede insertar.
        await using (var otra = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
        await using (var intento = await otra.Database.BeginTransactionAsync())
        {
            await CerrojosEstadoMaterializado.FijarTopeDeEsperaAsync(otra, "500ms");
            var concurrente = new RegistroAccesoRepository(otra);
            concurrente.Agregar(Entrada(_asignado, Guid.NewGuid()));
            var fallo = await FluentActions.Awaiting(() => concurrente.GuardarAsync()).Should().ThrowAsync<PostgresException>();
            fallo.Which.SqlState.Should().Be(PostgresErrorCodes.LockNotAvailable);
            await intento.RollbackAsync();
        }

        await baja.CommitAsync();
        await FluentActions.Awaiting(() => registros.GuardarAsync()).Should().ThrowAsync<EntradaEnCentroDeBajaException>();
        await porteria.SaveChangesAsync();
        (await porteria.RegistrosAcceso.AnyAsync()).Should().BeFalse("un guardado posterior tampoco debe insertar la entrada rechazada");
    }

    private async Task DarDeBajaAsync(CaeManagerDbContext contexto)
    {
        var centro = await contexto.Centros.SingleAsync(c => c.Id == _asignado.CentroId);
        centro.MarcarComoEliminado(_gestor);
        await new CentroRepository(contexto).GuardarBajasAsync([centro.Id], ct => contexto.SaveChangesAsync(ct), default);
    }

    // Decisión del 2026-11-25 (O0-3b): con la credencial revocada y una entrada abierta suya en el Centro, la portería solo ve
    // la salida. La entrada abierta solo la encuentra la lectura de la bitácora; sin ella, «credencial no válida» sin nombre.
    [Fact]
    public async Task Con_la_credencial_revocada_y_una_entrada_abierta_la_porteria_solo_ve_la_salida_y_la_traza_lleva_la_marca()
    {
        await using (var contexto = Contexto(_tceX.Id))
        {
            var credencial = await contexto.CredencialesAcceso.SingleAsync(c => c.Id == _credencial.Id);
            credencial.Revocar(MotivoRevocacionCredencial.PerdidaOExtravio, _gestor, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
        {
            contexto.RegistrosAcceso.Add(Entrada(_asignado, Guid.NewGuid()));
            await contexto.SaveChangesAsync();
        }

        await using var servicios = ComponerAplicacion();
        await using var ambito = servicios.CreateAsyncScope();
        var proveedor = ambito.ServiceProvider;
        var contextoDelAmbito = proveedor.GetRequiredService<CaeManagerDbContext>();
        proveedor.GetRequiredService<ILectorUltimoRegistroAcceso>().Should().BeSameAs(
            proveedor.GetRequiredService<IRegistroAccesoRepository>(),
            "la lectura de la comprobación es el repositorio de la bitácora del ámbito, con su mismo contexto");
        var handler = proveedor.GetRequiredService<IRequestHandler<ComprobarCredencialQuery, Result<ComprobacionCredencialDto>>>();
        handler.Should().BeOfType<ComprobarCredencialQueryHandler>();

        var resultado = await handler.Handle(new ComprobarCredencialQuery("token", _asignado.CentroId), CancellationToken.None);

        // 1. Solo la salida: el nombre y el DNI parcial (decisión del 2026-12-05), y ningún otro dato.
        resultado.EsExitoso.Should().BeTrue(resultado.Error.Codigo);
        var dto = resultado.Valor;
        (dto.Resultado, dto.SoloSalida, dto.Nombre, dto.DocumentoIdentidad).Should().Be(
            (ResultadoComprobacionCredencial.CredencialNoValida, true, "Ana Pérez", "****678Z"),
            "la lectura bajo RLS encuentra la entrada abierta de esa credencial en el Centro asignado");
        (dto.EmpresaContratistaId, dto.FechaMaxima, dto.TrabajadorId).Should().Be(
            ((Guid?)null, (DateOnly?)null, (Guid?)null));

        // 3. La lectura no dejó nada pendiente en el contexto del ámbito (si no, GuardarAsync habría fallado cerrado).
        contextoDelAmbito.ChangeTracker.Entries()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .Should().BeEmpty("la traza se guardó y nada ajeno queda para el próximo guardado del circuito");

        // 2. La traza de O0-1, guardada bajo el runtime, con la marca de solo salida y nada del Trabajador.
        await using var control = Contexto(_tceX.Id);
        var traza = await control.RegistrosAuditoria.AsNoTracking().SingleAsync(r =>
            r.EntidadTipo == RegistroAuditoria.EntidadTipoComprobacionCredencial && r.EntidadId == _asignado.CentroId);
        (traza.Accion, traza.UsuarioId).Should().Be((RegistroAuditoria.AccionCredencialComprobada, (Guid?)_portero));
        traza.DatosDespues.Should().Be("{\"Resultado\":\"CredencialNoValida\",\"SoloSalida\":true}");
        traza.DatosDespues.Should().NotContain("Ana").And.NotContain("12345678").And.NotContain("678Z")
            .And.NotContain(_trabajador.ToString());

        // Comprobar no escribe en la bitácora: sigue la entrada sola.
        (await control.RegistrosAcceso.CountAsync()).Should().Be(1);
    }

    // Decisión del 2026-12-24: con una credencial que vale, la portería ve desde cuándo está dentro mientras la entrada sigue
    // abierta, aunque no esté autorizado a entrar. La hora sale de la bitácora leída bajo RLS y no llega a la traza.
    [Fact]
    public async Task Con_una_credencial_que_vale_la_hora_de_la_entrada_abierta_se_ve_hasta_que_se_registra_la_salida()
    {
        var id = _asignado.CentroId;
        await using var servicios = ComponerAplicacion();
        await using var ambito = servicios.CreateAsyncScope();
        var proveedor = ambito.ServiceProvider;
        var comprobar = proveedor.GetRequiredService<IRequestHandler<ComprobarCredencialQuery, Result<ComprobacionCredencialDto>>>();
        var salir = proveedor.GetRequiredService<IRequestHandler<RegistrarSalidaCommand, Result<RegistroAccesoDto>>>();

        (await ComprobarSinAutorizarAsync()).DentroDesdeUtc.Should().BeNull("aún no hay ninguna entrada");

        await using (var porteria = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
        {
            porteria.RegistrosAcceso.Add(Entrada(_asignado, Guid.NewGuid()));
            await porteria.SaveChangesAsync();
        }

        await using var control = Contexto(_tceX.Id);
        var entrada = await control.RegistrosAcceso.AsNoTracking().SingleAsync();
        (await ComprobarSinAutorizarAsync()).DentroDesdeUtc.Should().Be(entrada.OcurridoEnUtc);
        (await control.RegistrosAcceso.CountAsync()).Should().Be(1, "comprobar no escribe en la bitácora");

        var salida = await salir.Handle(new("token", id, Guid.NewGuid(), entrada.Id), default);
        salida.EsExitoso.Should().BeTrue(salida.Error.Codigo);
        (await ComprobarSinAutorizarAsync()).DentroDesdeUtc.Should().BeNull("la entrada ya está cerrada");

        (await control.RegistrosAcceso.OrderBy(r => r.OcurridoEnUtc).Select(r => r.Tipo).ToListAsync())
            .Should().Equal(TipoRegistroAcceso.Entrada, TipoRegistroAcceso.Salida);
        (await control.RegistrosAuditoria.AsNoTracking()
                .Where(r => r.EntidadTipo == RegistroAuditoria.EntidadTipoComprobacionCredencial && r.EntidadId == id)
                .Select(r => r.DatosDespues).ToListAsync())
            .Should().HaveCount(3).And.OnlyContain(d => d == "{\"Resultado\":\"NoAutorizado\"}");

        async Task<ComprobacionCredencialDto> ComprobarSinAutorizarAsync()
        {
            var resultado = await comprobar.Handle(new ComprobarCredencialQuery("token", id), default);
            resultado.EsExitoso.Should().BeTrue(resultado.Error.Codigo);
            (resultado.Valor.Resultado, resultado.Valor.SoloSalida).Should().Be((ResultadoComprobacionCredencial.NoAutorizado, false));
            return resultado.Valor;
        }
    }

    // La entrada se abrió con un carné ya revocado y la persona llega con el nuevo. La portería no lee la ficha del Tenant TEC: si el
    // nuevo puede cerrar esa entrada lo decide app_inbound_tce_coteja_salida, desde la comprobación (sin cerrojo) y desde el registro.
    [Theory]
    [InlineData("12345678Z", true, false, false)]
    [InlineData("87654321X", false, false, false)]
    [InlineData("12345678Z", true, true, false)]
    [InlineData("87654321X", false, true, false)]
    [InlineData("12345678Z", true, false, true)]
    public async Task Con_la_entrada_abierta_con_otro_carne_la_hora_y_la_salida_dependen_de_la_vigencia_y_del_cotejo_de_identidad(
        string documentoDeLaFicha, bool coincide, bool caducado, bool cambioYRetorno)
    {
        Guid trabajadorId;
        await using (var tec = Contexto(_tecT.Id))
        {
            var empresa = new Empresa("Montajes Moncayo S.L.", "B10380194");
            tec.Empresas.Add(empresa);
            await tec.SaveChangesAsync();
            var trabajador = Trabajador.DeEmpresa(empresa.Id, "Ana", "Pérez", documentoDeLaFicha);
            tec.Trabajadores.Add(trabajador);
            await tec.SaveChangesAsync();
            trabajadorId = trabajador.Id;
        }

        CredencialAcceso anterior, nueva;
        await using (var tce = Contexto(_tceX.Id))
        {
            var sujeto = new CredencialAcceso.Sujeto(_tecT.Id, trabajadorId, "Ana Pérez", "12345678Z");
            anterior = CredencialAcceso.Emitir(sujeto, _gestor, DateTime.UtcNow.AddHours(-1), serieAnterior: null);
            tce.CredencialesAcceso.Add(anterior);
            await tce.SaveChangesAsync();
            anterior.Revocar(MotivoRevocacionCredencial.PerdidaOExtravio, _gestor, DateTime.UtcNow);
            await tce.SaveChangesAsync();
            nueva = CredencialAcceso.Emitir(sujeto, _gestor, DateTime.UtcNow, anterior.Serie);
            tce.CredencialesAcceso.Add(nueva);
            await tce.SaveChangesAsync();
        }

        await using (var porteria = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
        {
            porteria.RegistrosAcceso.Add(Entrada(_asignado, Guid.NewGuid(), anterior));
            await porteria.SaveChangesAsync();
        }

        if (cambioYRetorno)
        {
            await using var tec = Contexto(_tecT.Id);
            var trabajador = await tec.Trabajadores.SingleAsync(t => t.Id == trabajadorId);
            trabajador.CorregirDocumentoIdentidad("87654321X");
            await tec.SaveChangesAsync();
            trabajador.CorregirDocumentoIdentidad(documentoDeLaFicha);
            await tec.SaveChangesAsync();
        }

        await using var servicios = ComponerAplicacion(new FirmanteQueAcepta(nueva, _asignado.CentroId, dias: caducado ? -1 : 30));
        await using var ambito = servicios.CreateAsyncScope();
        var comprobar = ambito.ServiceProvider
            .GetRequiredService<IRequestHandler<ComprobarCredencialQuery, Result<ComprobacionCredencialDto>>>();
        var salir = ambito.ServiceProvider.GetRequiredService<IRequestHandler<RegistrarSalidaCommand, Result<RegistroAccesoDto>>>();
        await using var control = Contexto(_tceX.Id);
        var entrada = await control.RegistrosAcceso.AsNoTracking().SingleAsync();

        var comprobacion = await comprobar.Handle(new ComprobarCredencialQuery("token", _asignado.CentroId), default);

        comprobacion.EsExitoso.Should().BeTrue(comprobacion.Error.Codigo);
        var dto = comprobacion.Valor;
        var puedeSalir = coincide && !caducado && !cambioYRetorno;
        if (caducado)
            dto.Should().BeSameAs(ComprobacionCredencialDto.Caducado);
        (dto.Resultado, dto.SoloSalida, dto.RequiereReemision).Should().Be(
            (caducado ? ResultadoComprobacionCredencial.CarneCaducado : ResultadoComprobacionCredencial.NoAutorizado, false, false));
        dto.DentroDesdeUtc.Should().Be(puedeSalir ? entrada.OcurridoEnUtc : null);

        // El registro decide lo mismo que se ofreció.
        var salida = await salir.Handle(new("token", _asignado.CentroId, Guid.NewGuid(), entrada.Id), default);
        salida.EsExitoso.Should().Be(puedeSalir);
        if (!puedeSalir)
            salida.Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
        (await control.RegistrosAcceso.AsNoTracking().OrderBy(r => r.OcurridoEnUtc).Select(r => r.CredencialId).ToListAsync())
            .Should().Equal(puedeSalir ? new[] { anterior.Id, nueva.Id } : new[] { anterior.Id });
    }

    // Decisión del 2026-12-24: «carné caducado» solo si la credencial es de este Tenant TCE. La de otro no se encuentra bajo RLS y
    // responde como cualquier credencial que no vale, también en la traza.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_la_fecha_vencida_solo_se_dice_caducado_el_carne_de_este_Tenant_TCE(bool deOtroTenant)
    {
        var credencial = _credencial;
        if (deOtroTenant)
        {
            var otro = new Tenant("Tenant TCE Y");
            await using var ajeno = Contexto(otro.Id);
            ajeno.Tenants.Add(otro);
            await ajeno.SaveChangesAsync();
            credencial = CredencialAcceso.Emitir(
                new CredencialAcceso.Sujeto(_tecT.Id, _trabajador, "Ana Pérez", "12345678Z"), _gestor, DateTime.UtcNow, serieAnterior: null);
            ajeno.CredencialesAcceso.Add(credencial);
            await ajeno.SaveChangesAsync();
        }

        await using var servicios = ComponerAplicacion(new FirmanteQueAcepta(credencial, _asignado.CentroId, dias: -1));
        await using var ambito = servicios.CreateAsyncScope();
        var comprobar = ambito.ServiceProvider
            .GetRequiredService<IRequestHandler<ComprobarCredencialQuery, Result<ComprobacionCredencialDto>>>();

        var resultado = await comprobar.Handle(new ComprobarCredencialQuery("token", _asignado.CentroId), default);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Codigo);
        resultado.Valor.Should().BeSameAs(deOtroTenant ? ComprobacionCredencialDto.NoValida : ComprobacionCredencialDto.Caducado);
        await using var control = Contexto(_tceX.Id);
        (await control.RegistrosAuditoria.AsNoTracking().SingleAsync(r =>
                r.EntidadTipo == RegistroAuditoria.EntidadTipoComprobacionCredencial && r.EntidadId == _asignado.CentroId))
            .DatosDespues.Should().Be(deOtroTenant ? "{\"Resultado\":\"CredencialNoValida\"}" : "{\"Resultado\":\"CarneCaducado\"}");
    }

    /// <summary>
    /// La composición real de la aplicación, como <c>CobrosLiquidacionOperadorCaeRlsTests</c>: el handler, sus repositorios y el
    /// <see cref="CaeManagerDbContext"/> con ámbito salen del contenedor de producción, y el tráfico va como cae_app_runtime.
    /// </summary>
    private ServiceProvider ComponerAplicacion(IFirmanteCredencialAcceso? firmante = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CaeManagerDb"] = _cadena,
            ["ConnectionStrings:CaeManagerDbRuntime"] = BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            ["DataProtection:PermitirClavesSinCifrar"] = "true",
            ["AlmacenamientoArchivos:Ruta"] = Path.Combine(Path.GetTempPath(), "comprobar-credencial-" + Guid.NewGuid().ToString("N")),
        });
        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddScoped<IClienteActivoSeleccionado, SinTenantSeleccionado>();
        builder.Services.AddSingleton<ICurrentUserService>(new CurrentUserServiceFalso(
            _portero, Roles.ControlAcceso, tenantOrigenId: _tceX.Id, papel: PapelActivo.TenantDeOrigen));
        builder.Services.AddSingleton<ITenantActual>(new TenantActualAmbiental { TenantId = _tceX.Id });
        builder.Services.AddSingleton<IActorAuditoria>(new ActorFijo(ActorAuditoria.Normal(_portero)));
        builder.Services.AddSingleton<IAlcanceDatosService>(new AlcanceDatosServiceFalso());
        builder.Services.AddSingleton<IFirmanteCredencialAcceso>(firmante ?? new FirmanteQueAcepta(_credencial, _asignado.CentroId));
        builder.Services.TryAddSingleton(TimeProvider.System);
        // Nada de este test envía correo; si algo lo intentara, no sale.
        builder.Services.AddSingleton<IEmailService>(new ArnesPilotoOutbound.EspiaDeCorreo());
        return builder.Services.BuildServiceProvider();
    }

    private RegistroAcceso Entrada(RegistroAcceso.LugarRegistroAcceso lugar, Guid clave, CredencialAcceso? credencial = null)
    {
        credencial ??= _credencial;
        var ahora = DateTime.UtcNow.AddMinutes(-30);
        return RegistroAcceso.Registrar(
            TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb, lugar,
            new RegistroAcceso.Sujeto(credencial.Id, _tecT.Id, credencial.TrabajadorOrigenId, "Ana Pérez"),
            VeredictoRegistroAcceso.Autorizado, ahora, ahora, _portero, null, clave);
    }

    private async Task<RegistroAcceso.LugarRegistroAcceso> SembrarCentroAsync(string nombre, Guid? tenantId = null)
    {
        await using var contexto = Contexto(tenantId ?? _tceX.Id);
        // Dos Centros del mismo Tenant comparten sus dos Empresas.
        var cliente = await contexto.Empresas.SingleOrDefaultAsync(e => e.RazonSocial == "Cliente empresarial de X");
        var contratista = await contexto.Empresas.SingleOrDefaultAsync(e => e.RazonSocial == "Montajes Moncayo S.L.");
        if (cliente is null || contratista is null)
        {
            cliente = Empresa.CrearComoCliente("Cliente empresarial de X", "B10380186", false, null, null);
            contratista = new Empresa("Montajes Moncayo S.L.", "B10380194");
            contexto.Empresas.AddRange(cliente, contratista);
        }
        var centro = new Centro(cliente.Id, cliente.Id, nombre);
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();
        var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, DiaDeNegocio.Hoy().AddDays(-10), null, null);
        contexto.ContratosAcceso.Add(contrato);
        await contexto.SaveChangesAsync();
        return new RegistroAcceso.LugarRegistroAcceso(centro.Id, contrato.Id, contratista.Id);
    }

    // Sin usuario: identidad propietaria (siembra y lectura de control). Con usuario: cae_app_runtime con contexto firmado.
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null, string rol = Roles.GestorCae, bool reintentar = false)
    {
        ICurrentUserService? usuarioActual = usuario is { } id ? new CurrentUserServiceFalso(id, rol, tenantOrigenId: tenantId) : null;
        return Contexto(new TenantActualAmbiental { TenantId = tenantId }, usuarioActual, reintentar);
    }

    private CaeManagerDbContext Contexto(TenantActualAmbiental tenant, ICurrentUserService? usuarioActual, bool reintentar = false)
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuarioActual is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n =>
            {
                n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                if (reintentar) n.EnableRetryOnFailure();
            });
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuarioActual is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    /// <summary>Cualquier token es la credencial sembrada en el Centro pedido, con la fecha máxima a <paramref name="dias"/> días de hoy.</summary>
    private sealed class FirmanteQueAcepta(CredencialAcceso credencial, Guid centroId, int dias = 30) : IFirmanteCredencialAcceso
    {
        public IReadOnlyList<string> Firmar(CredencialParaFirmar credencialParaFirmar) => throw new NotSupportedException();

        public CredencialVerificada Verificar(string? token) =>
            new("k1", credencial.Id, credencial.Serie, [new CentroConFechaMaxima(centroId, DiaDeNegocio.Hoy().AddDays(dias))]);

        public IReadOnlyList<ClavePublicaCredencial> ClavesPublicasVigentes() => [];
    }

    /// <summary>La portería, sin Sesión Privilegiada ni Operación delegada.</summary>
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
