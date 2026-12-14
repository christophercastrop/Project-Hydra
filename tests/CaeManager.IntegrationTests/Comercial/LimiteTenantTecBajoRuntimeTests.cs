using CaeManager.Application.Centros.Commands.CrearCentro;
using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Commands.CrearDelegacionTenant;
using CaeManager.Application.Tenants.Commands.MarcarParticipanteTec;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.Infrastructure.Plataforma;
using CaeManager.Web.Services;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Comercial;

/// <summary>
/// D3 (decisiones de Chris del 2026-11-19) contra PostgreSQL real, con el pipeline de producción
/// (<see cref="IMediator"/>, <c>AddApplication()</c>, el <see cref="TenantRlsConnectionInterceptor"/> y la elevación):
/// el Tenant TEC marcado sin línea Outbound no ejecuta <see cref="CrearCentroCommand"/> ni
/// <see cref="CrearDelegacionTenantCommand"/>; con la línea Outbound vigente, sí; la línea de otro Tenant no abre; y el
/// marcador solo lo escribe en producción <see cref="MarcarTenantComoParticipanteTecCommand"/> bajo
/// <c>cae_app_aprovisionamiento</c>, nunca el runtime (la siembra de demostración lo escribe con la identidad de bootstrap). Los handlers de los dos Commands de alta se sustituyen por uno que solo anota que llegó: aquí se prueba
/// la guarda con la línea leída bajo RLS, no el alta.
/// </summary>
public class LimiteTenantTecBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _actorPlataforma = Guid.NewGuid();
    private readonly Guid _administrador = Guid.NewGuid();
    private readonly Tenant _plataforma = new("Organización de plataforma de prueba", esPlataforma: true);
    private readonly Tenant _tec = new("Tenant TEC de prueba");
    private readonly Tenant _sinMarcar = new("Tenant TEC por marcar de prueba");
    private readonly Tenant _otro = new("Otro Tenant de prueba");
    private readonly Tenant _operador = new("Operador CAE externo de prueba");

    private Guid _sesionDeAprovisionamiento;
    private Guid _sesionSobreTec;

    public async Task InitializeAsync()
    {
        await BaseDatosPostgresDePruebas.MigrarAsync(_cadenaConexion);
        await using (var contexto = CrearContexto(_sinMarcar.Id, new Seleccion(_sinMarcar.Id, null)))
        {
            var ahora = DateTime.UtcNow;
            contexto.Tenants.AddRange(_plataforma, _tec, _sinMarcar, _otro, _operador);

            var aprovisionamiento = ConcesionPrivilegio.SobreTenants(
                _actorPlataforma, CapacidadPrivilegio.Aprovisionamiento, [_sinMarcar.Id, _tec.Id],
                vigenciaDesde: ahora.AddMinutes(-10), vigenciaHasta: ahora.AddHours(4));
            contexto.ConcesionesPrivilegio.Add(aprovisionamiento);
            var sesion = SesionPrivilegiada.Abrir(
                aprovisionamiento, _sinMarcar.Id, "Marcar como participante TEC", ahora,
                ventana: TimeSpan.FromHours(1), usuarioSimuladoId: null, ticket: null);
            contexto.SesionesPrivilegiadas.Add(sesion);
            var sesionSobreTec = SesionPrivilegiada.Abrir(
                aprovisionamiento, _tec.Id, "Aprovisionar Centros del Tenant TEC", ahora,
                ventana: TimeSpan.FromHours(1), usuarioSimuladoId: null, ticket: null);
            contexto.SesionesPrivilegiadas.Add(sesionSobreTec);

            await contexto.SaveChangesAsync();
            _sesionDeAprovisionamiento = sesion.Id;
            _sesionSobreTec = sesionSobreTec.Id;
        }

        // El marcador de la siembra, como propietario: el trigger solo deja cambiarlo a él y a cae_app_aprovisionamiento.
        await EjecutarComoPropietarioAsync($"""UPDATE "Tenants" SET "EsParticipanteTec" = true WHERE "Id" = '{_tec.Id}';""");
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task El_Tenant_TEC_marcado_sin_linea_Outbound_no_crea_Centros_ni_delegaciones()
    {
        var (centro, llegoCentro) = await CrearCentroAsync(_tec.Id);
        centro.Error!.Codigo.Should().Be(ErroresLimiteTenantTec.OutboundCerrado.Codigo);
        llegoCentro.Should().BeFalse();

        var (delegacion, llegoDelegacion) = await CrearDelegacionAsync(_tec.Id);
        delegacion.Error!.Codigo.Should().Be(ErroresLimiteTenantTec.OutboundCerrado.Codigo);
        llegoDelegacion.Should().BeFalse();
    }

    [Fact]
    public async Task Con_la_linea_Outbound_vigente_el_Tenant_TEC_crea_Centros_y_delegaciones()
    {
        await EjecutarComoPropietarioAsync(InsertOutbound(_tec.Id));

        var (centro, llegoCentro) = await CrearCentroAsync(_tec.Id);
        centro.EsExitoso.Should().BeTrue(centro.EsFallido ? $"código: {centro.Error.Codigo}" : string.Empty);
        llegoCentro.Should().BeTrue();

        var (delegacion, llegoDelegacion) = await CrearDelegacionAsync(_tec.Id);
        delegacion.EsExitoso.Should().BeTrue(delegacion.EsFallido ? $"código: {delegacion.Error.Codigo}" : string.Empty);
        llegoDelegacion.Should().BeTrue();
    }

    [Fact]
    public async Task La_linea_Outbound_finalizada_no_abre()
    {
        await EjecutarComoPropietarioAsync(InsertOutbound(_tec.Id, finalizado: true));

        var (centro, llego) = await CrearCentroAsync(_tec.Id);

        centro.Error!.Codigo.Should().Be(ErroresLimiteTenantTec.OutboundCerrado.Codigo);
        llego.Should().BeFalse();
    }

    [Fact]
    public async Task La_linea_Outbound_de_otro_Tenant_no_abre()
    {
        await EjecutarComoPropietarioAsync(InsertOutbound(_otro.Id));

        var (centro, llego) = await CrearCentroAsync(_tec.Id);

        centro.Error!.Codigo.Should().Be(ErroresLimiteTenantTec.OutboundCerrado.Codigo,
            "la línea de otro Tenant no la ve la RLS ni la consulta, que filtra por el Tenant beneficiario");
        llego.Should().BeFalse();
    }

    [Fact]
    public async Task Un_Tenant_sin_marcar_crea_Centros_sin_linea_Outbound()
    {
        var (centro, llego) = await CrearCentroAsync(_otro.Id);

        centro.EsExitoso.Should().BeTrue(centro.EsFallido ? $"código: {centro.Error.Codigo}" : string.Empty);
        llego.Should().BeTrue("D3 solo restringe a los Tenants marcados");
    }

    [Fact]
    public async Task Con_Sesion_Privilegiada_de_Aprovisionamiento_el_Tenant_TEC_sin_linea_Outbound_sigue_sin_crear_Centros()
    {
        // DN-6: el límite no mira al actor. CrearCentroCommand es un IComandoDeAprovisionamiento, así que la autorización
        // deja pasar la sesión sobre el Tenant TEC y lo que deniega es el límite, con su código; el control de abajo, con la
        // línea vigente y la misma sesión, demuestra que la denegación no viene de la autorización ni de otra guarda.
        var (cerrado, llegoCerrado) = await CrearCentroAsync(_tec.Id, _sesionSobreTec);
        cerrado.Error!.Codigo.Should().Be(ErroresLimiteTenantTec.OutboundCerrado.Codigo);
        llegoCerrado.Should().BeFalse();

        await EjecutarComoPropietarioAsync(InsertOutbound(_tec.Id));

        var (abierto, llegoAbierto) = await CrearCentroAsync(_tec.Id, _sesionSobreTec);
        abierto.EsExitoso.Should().BeTrue(abierto.EsFallido ? $"código: {abierto.Error.Codigo}" : string.Empty);
        llegoAbierto.Should().BeTrue();
    }

    [Theory]
    [InlineData("distinto")]
    [InlineData("sin propia")]
    [InlineData("eliminada")]
    [InlineData("dos propias")]
    [InlineData("sin CIF")]
    public async Task Sin_una_unica_Empresa_propia_viva_con_ese_CIF_no_queda_ninguna_escritura(string caso)
    {
        var propia = new Empresa("Empresa propia", "B12345674");
        if (caso == "eliminada")
            propia.MarcarComoEliminado(_administrador);

        Empresa[] empresas = caso switch
        {
            "distinto" => [new Empresa("Empresa propia", "B10380194")],
            "sin propia" => [Empresa.CrearComoContraparte("Empresa contraparte", "B12345674")],
            "eliminada" => [propia],
            "dos propias" => [propia, new Empresa("Segunda propia", "B10380194")],
            "sin CIF" => [new Empresa("Empresa propia")],
            _ => throw new ArgumentOutOfRangeException(nameof(caso)),
        };
        await SembrarEmpresasAsync(_sinMarcar.Id, empresas);
        await ComprobarRechazoSinEscriturasAsync("B12345674");
    }

    private async Task SembrarEmpresasAsync(Guid tenantId, params Empresa[] empresas)
    {
        await using var contexto = CrearContexto(tenantId, new Seleccion(tenantId, null));
        contexto.Empresas.AddRange(empresas);
        await contexto.SaveChangesAsync();
    }

    private async Task ComprobarRechazoSinEscriturasAsync(string cif)
    {
        await using var proveedor = ConstruirProveedor(_sinMarcar.Id, _sesionDeAprovisionamiento, rol: null, _plataforma.Id);
        var resultado = await proveedor.GetRequiredService<IMediator>().Send(new MarcarTenantComoParticipanteTecCommand(cif));
        resultado.Error!.Codigo.Should().Be(ErroresMarcarParticipanteTec.CifNoCoincideConEmpresaPropia.Codigo);

        // Ni siquiera el siguiente guardado del circuito debe arrastrar la marca, el CIF o su auditoría.
        await proveedor.GetRequiredService<CaeManagerDbContext>().SaveChangesAsync();
        (await MarcadorComoPropietarioAsync(_sinMarcar.Id)).Should().BeFalse();
        (await CifComoPropietarioAsync(_sinMarcar.Id)).Should().BeNull();
        await SinAuditoriaDeAcreditacionAsync();
    }

    private async Task SinAuditoriaDeAcreditacionAsync()
    {
        await using var conexion = new NpgsqlConnection(_cadenaConexion);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """
            SELECT count(*) FROM "RegistrosAuditoria"
            WHERE "EntidadId" = @id AND "EntidadTipo" IN ('Tenant', 'CifPropietarioTenant')
            """, conexion);
        comando.Parameters.AddWithValue("id", _sinMarcar.Id);
        (await comando.ExecuteScalarAsync()).Should().Be(0L);
    }

    [Fact]
    public async Task Si_la_edicion_del_CIF_esta_en_curso_espera_y_rechaza_el_CIF_anterior()
    {
        await SembrarEmpresasAsync(_sinMarcar.Id, new Empresa("Empresa propia", "B12345674"));
        await using var edicion = CrearContexto(_sinMarcar.Id, new Seleccion(_sinMarcar.Id, null));
        await using var transaccion = await edicion.Database.BeginTransactionAsync();
        var propia = await edicion.Empresas.SingleAsync(e => e.EsPropia);
        propia.Actualizar(propia.RazonSocial, "B10380194");
        await edicion.SaveChangesAsync();

        var intento = ComprobarRechazoSinEscriturasAsync("B12345674");
        await using var observadora = new NpgsqlConnection(_cadenaConexion);
        await observadora.OpenAsync();
        await using var espera = new NpgsqlCommand(
            "SELECT EXISTS (SELECT FROM pg_stat_activity WHERE datname = current_database() AND @editor = ANY(pg_blocking_pids(pid)))",
            observadora);
        espera.Parameters.AddWithValue("editor", ((NpgsqlConnection)edicion.Database.GetDbConnection()).ProcessID);
        var limite = DateTime.UtcNow.AddSeconds(15);
        while ((bool)(await espera.ExecuteScalarAsync())! == false)
        {
            if (intento.IsCompleted)
            {
                await intento;
                throw new InvalidOperationException("La acreditación terminó sin esperar la edición del CIF.");
            }
            DateTime.UtcNow.Should().BeBefore(limite, "la lectura debe esperar el bloqueo de la fila de la Empresa propia");
            await Task.Delay(20);
        }

        await transaccion.CommitAsync();
        await intento;
    }

    [Theory]
    [InlineData("B12345674")]
    [InlineData(" b-1234567-4 ")]
    public async Task El_comando_de_plataforma_solo_marca_con_el_CIF_propio_normalizado(string cif)
    {
        await SembrarEmpresasAsync(_sinMarcar.Id, new Empresa("Empresa propia", "B12345674"),
            Empresa.CrearComoContraparte("Empresa contraparte", "B10380194"));
        await ComprobarRechazoSinEscriturasAsync("B10380194");

        await using var proveedor = ConstruirProveedor(_sinMarcar.Id, _sesionDeAprovisionamiento, rol: null, _plataforma.Id);
        var resultado = await proveedor.GetRequiredService<IMediator>().Send(new MarcarTenantComoParticipanteTecCommand(cif));

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? $"código: {resultado.Error.Codigo}" : string.Empty);
        (await MarcadorComoPropietarioAsync(_sinMarcar.Id)).Should().BeTrue();
        (await CifComoPropietarioAsync(_sinMarcar.Id)).Should().Be("B12345674", "el CIF declarado se guarda normalizado");

        // La verificación queda auditada en el Tenant marcado: quién (el Actor real de la Sesión Privilegiada) y cuándo, con
        // el CIF enmascarado: RegistrosAuditoria la leen roles que no leen CifsPropietarioTenant (AuditoriaInterceptor,
        // punto 16).
        var (actor, datos) = await AuditoriaDelCifComoPropietarioAsync(_sinMarcar.Id);
        actor.Should().Be(_actorPlataforma);
        datos.Should().NotContain("B12345674").And.Contain(nameof(CifPropietarioTenant.Cif)).And.Contain("***");
    }

    [Fact]
    public async Task El_CIF_de_B_no_acredita_A_y_el_contrato_del_Cliente_empresarial_se_vincula_solo_a_B()
    {
        const string cifB = "B10380194";
        await SembrarEmpresasAsync(_sinMarcar.Id, new Empresa("Empresa propia de A", "B12345674"));
        await SembrarEmpresasAsync(_tec.Id, new Empresa("Empresa propia de B", cifB));
        var contrato = await CrearContratoDeBAsync(cifB);

        await ComprobarRechazoSinEscriturasAsync(cifB);
        (await VincularComoRuntimeAsync(contrato)).Should().Be("SinCoincidencia");

        await using var proveedor = ConstruirProveedor(_tec.Id, _sesionSobreTec, rol: null, _plataforma.Id);
        var alta = await proveedor.GetRequiredService<IMediator>().Send(new MarcarTenantComoParticipanteTecCommand(cifB));
        alta.EsExitoso.Should().BeTrue();
        (await CifComoPropietarioAsync(_tec.Id)).Should().Be(cifB);
        (await VincularComoRuntimeAsync(contrato)).Should().Be("Vinculado");

        await using var lectura = CrearContexto(_otro.Id, new Seleccion(_otro.Id, null));
        (await lectura.ContratosAcceso.SingleAsync(c => c.Id == contrato.Id)).TenantContratistaId.Should().Be(_tec.Id);
    }

    private async Task<ContratoAcceso> CrearContratoDeBAsync(string cifB)
    {
        // La identidad propietaria prepara la línea y el contrato del Tenant del Cliente empresarial.
        var tenant = new TenantActualAmbiental { TenantId = _otro.Id };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(_cadenaConexion)
            .AddInterceptors(new TenantSelladoInterceptor(tenant)).Options;
        await using var contexto = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
        contexto.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.Inbound, "cus_Pagador",
            TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow));
        var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
        var contraparte = Empresa.CrearComoContraparte("Empresa contratista B", cifB);
        contexto.Empresas.AddRange(cliente, contraparte);
        var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo");
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();
        var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contraparte.Id, DiaDeNegocio.Hoy().AddDays(-10), null, null);
        contexto.ContratosAcceso.Add(contrato);
        await contexto.SaveChangesAsync();
        return contrato;
    }

    private async Task<string?> VincularComoRuntimeAsync(ContratoAcceso contrato)
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _otro.Id, tenantOrigenId: _otro.Id, usuarioId: _administrador,
            local: true, transaccion: transaccion);
        await using var comando = new NpgsqlCommand(
            "SELECT app_inbound_vincular_contrato_por_cif(@contrato, @version)", conexion, transaccion);
        comando.Parameters.AddWithValue("contrato", contrato.Id);
        comando.Parameters.AddWithValue("version", contrato.Version);
        var resultado = (string?)await comando.ExecuteScalarAsync();
        await transaccion.CommitAsync();
        return resultado;
    }

    [Fact]
    public async Task Un_CIF_ya_declarado_por_otro_Tenant_no_marca_ni_guarda_nada()
    {
        await SembrarEmpresasAsync(_sinMarcar.Id, new Empresa("Empresa propia de A", "B12345674"));
        await SembrarEmpresasAsync(_tec.Id, new Empresa("Empresa propia de B", "B12345674"));
        await using (var otro = ConstruirProveedor(_tec.Id, _sesionSobreTec, rol: null, _plataforma.Id))
        {
            var alta = await otro.GetRequiredService<IMediator>().Send(new MarcarTenantComoParticipanteTecCommand("B12345674"));
            alta.EsExitoso.Should().BeTrue();
        }

        await using var proveedor = ConstruirProveedor(_sinMarcar.Id, _sesionDeAprovisionamiento, rol: null, _plataforma.Id);
        var resultado = await proveedor.GetRequiredService<IMediator>().Send(new MarcarTenantComoParticipanteTecCommand("B12345674"));

        resultado.Error!.Codigo.Should().Be(ErroresMarcarParticipanteTec.CifYaDeclarado.Codigo);
        (await MarcadorComoPropietarioAsync(_sinMarcar.Id)).Should().BeFalse("la marca y el CIF van en la misma transacción");
        (await CifComoPropietarioAsync(_sinMarcar.Id)).Should().BeNull();

        // El contexto del circuito queda vacío: un guardado posterior no escribe la marca rechazada.
        await proveedor.GetRequiredService<CaeManagerDbContext>().SaveChangesAsync();
        (await MarcadorComoPropietarioAsync(_sinMarcar.Id)).Should().BeFalse();
        await SinAuditoriaDeAcreditacionAsync();
    }

    [Fact]
    public async Task Un_Tenant_ya_marcado_sin_CIF_lo_recibe_y_con_CIF_no_lo_cambia()
    {
        await SembrarEmpresasAsync(_tec.Id, new Empresa("Empresa propia", "12345678Z"));
        await using (var proveedor = ConstruirProveedor(_tec.Id, _sesionSobreTec, rol: null, _plataforma.Id))
        {
            var resultado = await proveedor.GetRequiredService<IMediator>().Send(new MarcarTenantComoParticipanteTecCommand("12345678Z"));
            resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? $"código: {resultado.Error.Codigo}" : string.Empty);
        }

        (await CifComoPropietarioAsync(_tec.Id)).Should().Be("12345678Z");

        await using (var proveedor = ConstruirProveedor(_tec.Id, _sesionSobreTec, rol: null, _plataforma.Id))
        {
            var resultado = await proveedor.GetRequiredService<IMediator>().Send(new MarcarTenantComoParticipanteTecCommand("B12345674"));
            resultado.Error!.Codigo.Should().Be(ErroresMarcarParticipanteTec.CifNoCoincideConEmpresaPropia.Codigo);
        }

        // Incluso si la Empresa propia cambia después, la clave del Tenant impide sustituir la declaración.
        await using (var edicion = CrearContexto(_tec.Id, new Seleccion(_tec.Id, null)))
        {
            var propia = await edicion.Empresas.SingleAsync(e => e.EsPropia);
            propia.Actualizar(propia.RazonSocial, "B12345674");
            await edicion.SaveChangesAsync();
        }
        await using (var proveedor = ConstruirProveedor(_tec.Id, _sesionSobreTec, rol: null, _plataforma.Id))
        {
            var resultado = await proveedor.GetRequiredService<IMediator>().Send(new MarcarTenantComoParticipanteTecCommand("B12345674"));
            resultado.Error!.Codigo.Should().Be(ErroresMarcarParticipanteTec.CifYaDeclaradoEnLaOrganizacion.Codigo);
        }

        (await CifComoPropietarioAsync(_tec.Id)).Should().Be("12345678Z");
        (await MarcadorComoPropietarioAsync(_tec.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task El_Administrador_sin_Sesion_Privilegiada_no_se_marca()
    {
        await using var proveedor = ConstruirProveedor(_sinMarcar.Id, sesion: null, rol: "Administrador", _sinMarcar.Id);
        var resultado = await proveedor.GetRequiredService<IMediator>().Send(new MarcarTenantComoParticipanteTecCommand("B12345674"));

        resultado.EsExitoso.Should().BeFalse();
        (await MarcadorComoPropietarioAsync(_sinMarcar.Id)).Should().BeFalse();
        (await CifComoPropietarioAsync(_sinMarcar.Id)).Should().BeNull();
    }

    [Fact]
    public async Task El_runtime_no_cambia_el_marcador_con_SQL_directo()
    {
        var (sqlState, _) = await SqlStateComoAsync("cae_app_runtime", _sinMarcar.Id,
            $"""UPDATE "Tenants" SET "EsParticipanteTec" = true WHERE "Id" = '{_sinMarcar.Id}';""");

        sqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        (await MarcadorComoPropietarioAsync(_sinMarcar.Id)).Should().BeFalse();
    }

    private async Task<(Result<Guid> Resultado, bool LlegoAlHandler)> CrearCentroAsync(Guid tenantId, Guid? sesion = null)
    {
        var handler = new HandlerQueAnota<CrearCentroCommand>();
        await using var proveedor = ConstruirProveedor(tenantId, sesion,
            rol: sesion is null ? "Administrador" : null, sesion is null ? tenantId : _plataforma.Id,
            s => s.AddSingleton<IRequestHandler<CrearCentroCommand, Result<Guid>>>(handler));
        var resultado = await proveedor.GetRequiredService<IMediator>().Send(
            new CrearCentroCommand(Guid.NewGuid(), Guid.NewGuid(), "Centro de prueba", null, null, null, null));
        return (resultado, handler.Llego);
    }

    private async Task<(Result<Guid> Resultado, bool LlegoAlHandler)> CrearDelegacionAsync(Guid tenantId)
    {
        var handler = new HandlerQueAnota<CrearDelegacionTenantCommand>();
        await using var proveedor = ConstruirProveedor(tenantId, sesion: null, rol: "Administrador", tenantId,
            s => s.AddSingleton<IRequestHandler<CrearDelegacionTenantCommand, Result<Guid>>>(handler));
        var resultado = await proveedor.GetRequiredService<IMediator>().Send(
            new CrearDelegacionTenantCommand(_operador.Id, tenantId));
        return (resultado, handler.Llego);
    }

    private static string InsertOutbound(Guid tenantId, bool finalizado = false) =>
        $"""
        INSERT INTO "ProductosContratados" ("Id", "Linea", "PagadorStripeCustomerId", "Tramo", "Modalidad",
            "VigenteDesdeUtc", "VigenteHastaUtc", "Estado", "TenantId", "Version", "CreadoEnUtc", "EstaEliminado")
        VALUES ('{Guid.NewGuid()}', 'OutboundGestionPropia', 'cus_X', 'De1A10', 'Anual', now() - interval '1 day',
            {(finalizado ? "now()" : "NULL")}, '{(finalizado ? "Finalizado" : "Vigente")}', '{tenantId}', '{Guid.NewGuid()}',
            now(), false);
        """;

    private ServiceProvider ConstruirProveedor(
        Guid tenantId, Guid? sesion, string? rol, Guid tenantOrigenId, Action<IServiceCollection>? sustituir = null)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenantId };
        var usuario = sesion is null ? _administrador : _actorPlataforma;
        var currentUser = new CurrentUserServiceFalso(usuario, rol: rol, tenantOrigenId: tenantOrigenId,
            papel: PapelActivo.TenantDeOrigen);
        var seleccion = new Seleccion(tenantId, sesion);
        var actorAuditoria = new ActorAuditoriaDesdeSesion(currentUser, seleccion, currentUser);
        var dbContext = CrearContexto(tenantId, seleccion, currentUser, actorAuditoria);

        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddApplication();

        servicios.AddSingleton<ICurrentUserService>(currentUser);
        servicios.AddSingleton<ITenantActual>(tenantActual);
        servicios.AddSingleton<IClienteActivoSeleccionado>(seleccion);
        servicios.AddSingleton(dbContext);
        servicios.AddSingleton(TimeProvider.System);

        servicios.AddSingleton<IPlataformaQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        servicios.AddSingleton<ISesionPrivilegiadaActual>(sp => new SesionPrivilegiadaActual(
            sp.GetRequiredService<IPlataformaQueryContext>(), seleccion, currentUser));
        servicios.AddSingleton<IElevacionEscrituraPrivilegiada>(sp =>
            new ElevacionEscrituraPrivilegiada(sp.GetRequiredService<CaeManagerDbContext>()));

        servicios.AddSingleton<IUnitOfWork>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        servicios.AddSingleton<ITenantsQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        servicios.AddSingleton<IEncargosAdministracionQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        // Lo que lee la guarda de D3: la línea Outbound bajo la RLS del Tenant activo y, sobre una delegación, la delegación.
        servicios.AddSingleton<ILineaOutboundQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        servicios.AddSingleton<IDelegacionTenantRepository>(sp => new DelegacionTenantRepository(sp.GetRequiredService<CaeManagerDbContext>()));
        servicios.AddSingleton<ITenantRepository>(sp => new TenantRepository(sp.GetRequiredService<CaeManagerDbContext>()));
        servicios.AddSingleton<ICifPropietarioTenantRepository>(sp => new CifPropietarioTenantRepository(sp.GetRequiredService<CaeManagerDbContext>()));
        servicios.AddSingleton<ITransaccionDeComando>(sp => new TransaccionDeComando(sp.GetRequiredService<CaeManagerDbContext>()));
        servicios.AddSingleton<IActorAuditoria>(actorAuditoria);

        sustituir?.Invoke(servicios);
        return servicios.BuildServiceProvider();
    }

    private CaeManagerDbContext CrearContexto(
        Guid tenantId, IClienteActivoSeleccionado seleccion, ICurrentUserService? currentUserService = null,
        IActorAuditoria? actorAuditoria = null)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenantId };
        var rls = new TenantRlsConnectionInterceptor(
            tenantActual, seleccion,
            currentUserService ?? new CurrentUserServiceFalso(_actorPlataforma, rol: null, tenantOrigenId: tenantId),
            BaseDatosPostgresDePruebas.FirmanteContextoRls);
        // El proveedor de comandos entra como runtime y el interceptor eleva la sesión de aprovisionamiento.
        var cadena = currentUserService is null ? _cadenaConexion : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion);
        var constructor = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(cadena, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        if (actorAuditoria is null)
            constructor.AddInterceptors(new TenantSelladoInterceptor(tenantActual), rls);
        else
            constructor.AddInterceptors(
                new AuditoriaInterceptor(actorAuditoria), rls, new TenantSelladoInterceptor(tenantActual),
                new ConcurrenciaOptimistaInterceptor());

        return new CaeManagerDbContext(constructor.Options, new EphemeralDataProtectionProvider(), tenantActual);
    }

    private async Task<bool> MarcadorComoPropietarioAsync(Guid tenantId)
    {
        await using var conexion = new NpgsqlConnection(_cadenaConexion);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            $"""SELECT "EsParticipanteTec" FROM "Tenants" WHERE "Id" = '{tenantId}';""", conexion);
        return (bool)(await comando.ExecuteScalarAsync())!;
    }

    /// <summary>El CIF declarado del Tenant, o null; la conexión de pruebas evita la RLS de CifsPropietarioTenant.</summary>
    private async Task<string?> CifComoPropietarioAsync(Guid tenantId)
    {
        await using var conexion = new NpgsqlConnection(_cadenaConexion);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            $"""SELECT "Cif" FROM "CifsPropietarioTenant" WHERE "TenantId" = '{tenantId}';""", conexion);
        return await comando.ExecuteScalarAsync() as string;
    }

    private async Task<(Guid? ActorReal, string Datos)> AuditoriaDelCifComoPropietarioAsync(Guid tenantId)
    {
        await using var conexion = new NpgsqlConnection(_cadenaConexion);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            $"""
            SELECT "ActorRealUsuarioId", "DatosDespues" FROM "RegistrosAuditoria"
            WHERE "EntidadTipo" = 'CifPropietarioTenant' AND "EntidadId" = '{tenantId}' AND "Accion" = 'Creado';
            """, conexion);
        await using var lector = await comando.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue("la declaración del CIF deja su registro de auditoría");
        var resultado = (lector.IsDBNull(0) ? (Guid?)null : lector.GetGuid(0), lector.GetString(1));
        (await lector.ReadAsync()).Should().BeFalse("un solo registro por declaración");
        return resultado;
    }

    private async Task EjecutarComoPropietarioAsync(string sql)
    {
        await using var conexion = new NpgsqlConnection(_cadenaConexion);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexion);
        await comando.ExecuteNonQueryAsync();
    }

    /// <summary>Ejecuta <paramref name="sql"/> como <paramref name="rol"/>, con el contexto firmado, y lo deshace.</summary>
    private async Task<(string? SqlState, int Filas)> SqlStateComoAsync(string rol, Guid tenantContexto, string sql)
    {
        await using var conexion = new NpgsqlConnection(_cadenaConexion);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();

        var contextoFirmado = await ContextoRlsDePruebas.FirmarAsync(conexion, tenantId: tenantContexto);
        await using (var preparar = conexion.CreateCommand())
        {
            preparar.Transaction = transaccion;
            preparar.CommandText = $"SELECT set_config('app.contexto', @contexto, true); SET LOCAL ROLE {rol};";
            preparar.Parameters.AddWithValue("contexto", contextoFirmado);
            await preparar.ExecuteNonQueryAsync();
        }

        try
        {
            await using var comando = conexion.CreateCommand();
            comando.Transaction = transaccion;
            comando.CommandText = sql;
            return (null, await comando.ExecuteNonQueryAsync());
        }
        catch (PostgresException ex)
        {
            return (ex.SqlState, -1);
        }
        finally
        {
            await transaccion.RollbackAsync();
        }
    }

    private sealed class HandlerQueAnota<TCommand> : IRequestHandler<TCommand, Result<Guid>>
        where TCommand : IRequest<Result<Guid>>
    {
        public bool Llego { get; private set; }

        public Task<Result<Guid>> Handle(TCommand request, CancellationToken cancellationToken)
        {
            Llego = true;
            return Task.FromResult(Result.Exito(Guid.NewGuid()));
        }
    }

    private sealed class Seleccion(Guid tenantSeleccionado, Guid? sesionPrivilegiadaId) : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => tenantSeleccionado;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => sesionPrivilegiadaId;
    }
}
