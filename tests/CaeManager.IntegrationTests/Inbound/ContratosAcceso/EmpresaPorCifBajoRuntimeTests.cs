using System.Data;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

/// <summary>
/// Cotejo de CIF del alta de una Empresa contratista (B-07, Q-2, cruce X-5): <c>app_inbound_empresa_por_cif(p_cif)</c> bajo
/// <c>cae_app_runtime</c> con el contexto firmado. Un Tenant TCE con la línea Inbound vigente recibe solo razón social y CIF
/// del Tenant TEC activo cuyo CIF de Tenant propietario (<c>CifsPropietarioTenant</c>) es el cotejado, con la razón social de
/// su Empresa propia única, o nada; cada cotejo deja traza en su Tenant y, si hay coincidencia, también en el Tenant TEC, que
/// solo ve la suya; y pasado el límite de frecuencia (por Usuario, sumado entre Tenants TCE, y por Tenant TCE) el cotejo se
/// rechaza. Reglas de la decisión de Chris del 2026-12-02.
/// </summary>
public partial class EmpresaPorCifBajoRuntimeTests : IAsyncLifetime
{
    private const string Funcion = "public.app_inbound_empresa_por_cif(text)";
    private const string CifTec = "B10380194";
    private const string CifSuspendido = "B10380210";
    private const string CifNoParticipante = "B10380228";
    private const string CifDosPropias = "B10380236";
    private const string CifOtroTec = "B10380244";
    private const string CifSinTenant = "B10380251";
    private const string CifSoloDelTce = "B10380277";
    private const string CifEliminada = "B10380285";
    private const string CifSuspendidaComercial = "B10380301";
    private const string CifSuplantado = "B10380319";
    private const string CifOcultador = "B10380327";
    private const string CifSoloEliminada = "B10380335";
    private const string CifPlataforma = "B10380343";
    // IN-04: un CIF válido que no está en ninguna tabla. Lo que responda tiene que ser lo mismo que con un CIF que existe en
    // otro Tenant y no se revela.
    private const string CifInexistente = "B10380392";
    private const string DniAutonomo = "12345678Z";
    private const string NieAutonomo = "X1234567L";

    // Contactos de la Empresa propia del Tenant TEC: ninguno puede salir del cotejo.
    private static readonly string[] Contactos =
        ["prevencion@moncayo.test", "600111222", "Spa Prevención Moncayo", "Lucía Técnica Prl", "lucia.prl@moncayo.test", "Mutua de prueba"];

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Logística Delta Sur S.A.");
    private readonly Tenant _otroTce = new("Segundo Tenant TCE que opera la misma Gestora CAE");
    private readonly Tenant _tceSinLinea = new("Tenant TCE sin línea Inbound");
    private readonly Tenant _tceLineaFutura = new("Tenant TCE con la línea Inbound aún sin empezar");
    private readonly Tenant _tceLineaFinalizada = new("Tenant TCE con la línea Inbound finalizada");
    private readonly Tenant _tceLineaEliminada = new("Tenant TCE con la línea Inbound eliminada");
    private readonly Tenant _tceSoloOutbound = new("Tenant TCE con solo la línea Outbound");
    private readonly Tenant _tec = new("Montajes Moncayo S.L.");
    private readonly Tenant _otroTec = new("Otro Tenant TEC de prueba");
    private readonly Tenant _tecSuspendido = new("Tenant TEC suspendido");
    private readonly Tenant _tecSuspendidaComercial = new("Tenant TEC con la suscripción suspendida");
    private readonly Tenant _noParticipante = new("Tenant sin marca de participante TEC");
    private readonly Tenant _tecDosPropias = new("Tenant TEC con dos Empresas propias");
    private readonly Tenant _tecAutonomo = new("Tenant TEC de un autónomo");
    private readonly Tenant _tecAutonomoNie = new("Tenant TEC de un autónomo con NIE");
    private readonly Tenant _tecPlataforma = new("Tenant de plataforma marcado como participante TEC");
    private readonly Tenant _tecImpostor = new("Tenant TEC sin CIF de Tenant propietario declarado");
    private readonly Tenant _tecOcultador = new("Tenant TEC que reescribe el CIF de su Empresa propia");
    private readonly Tenant _tecEliminada = new("Tenant TEC con una Empresa propia eliminada y otra activa");
    private readonly Tenant _tecSoloEliminada = new("Tenant TEC con su única Empresa propia eliminada");
    private readonly Guid _gestora = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tce.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tce, _otroTce, _tceSinLinea, _tceLineaFutura, _tceLineaFinalizada, _tceLineaEliminada, _tceSoloOutbound,
                _tec, _otroTec, _tecSuspendido, _tecSuspendidaComercial, _noParticipante, _tecDosPropias, _tecAutonomo, _tecAutonomoNie,
                _tecPlataforma, _tecImpostor, _tecOcultador, _tecEliminada, _tecSoloEliminada);
            // El Tenant TCE también está marcado como participante TEC (abajo), con su CIF de Tenant propietario y una sola
            // Empresa propia: sin el predicado que excluye al Tenant que pregunta, se revelaría a sí mismo.
            contexto.Empresas.Add(new Empresa("Logística Delta Sur S.A.", CifSoloDelTce));
            contexto.ProductosContratados.Add(LineaInbound());
            await contexto.SaveChangesAsync();
        }

        // Líneas Inbound que se pasan abajo a una vigencia aún sin empezar, a finalizada o a eliminada: ninguna coteja.
        foreach (var tenant in new[] { _otroTce.Id, _tceLineaFutura.Id, _tceLineaFinalizada.Id, _tceLineaEliminada.Id })
        {
            await using var contexto = Contexto(tenant);
            contexto.ProductosContratados.Add(LineaInbound());
            await contexto.SaveChangesAsync();
        }
        await using (var contexto = Contexto(_tceSoloOutbound.Id))
        {
            contexto.ProductosContratados.Add(Linea(LineaProductoContratado.OutboundGestionPropia));
            await contexto.SaveChangesAsync();
        }

        await EmpresaPropiaAsync(_tec.Id, "Montajes Moncayo S.L.", CifTec);
        // Una ficha contraparte (no propia) junto a la Empresa propia única: sin el predicado EsPropia, el Tenant tendría dos
        // y cotejar CifOtroTec fallaría cerrado.
        await EmpresaPropiaAsync(_otroTec.Id, "Otro contratista S.L.", CifOtroTec);
        await using (var contexto = Contexto(_otroTec.Id))
        {
            contexto.Empresas.Add(Empresa.CrearComoContraparte("Contraparte del otro Tenant TEC", CifSinTenant));
            await contexto.SaveChangesAsync();
        }
        await EmpresaPropiaAsync(_tecSuspendido.Id, "Suspendida S.L.", CifSuspendido);
        await EmpresaPropiaAsync(_tecSuspendidaComercial.Id, "Suscripción suspendida S.L.", CifSuspendidaComercial);
        await EmpresaPropiaAsync(_noParticipante.Id, "Sin marca S.L.", CifNoParticipante);
        await EmpresaPropiaAsync(_tecDosPropias.Id, "Primera del grupo S.L.", CifDosPropias);
        await EmpresaPropiaAsync(_tecDosPropias.Id, "Hermana del grupo S.L.", "B10380269");
        await EmpresaPropiaAsync(_tecAutonomo.Id, "Juan Autónomo Pérez", DniAutonomo);
        await EmpresaPropiaAsync(_tecAutonomoNie.Id, "Ana Autónoma Extranjera", NieAutonomo);
        // Un Tenant marcado como de plataforma (abajo) y como participante TEC, con su CIF y una sola Empresa propia: solo el
        // predicado que excluye la plataforma lo oculta.
        await EmpresaPropiaAsync(_tecPlataforma.Id, "Plataforma S.L.", CifPlataforma);
        // Suplantación: un Tenant TEC sin CIF de Tenant propietario pone en su Empresa propia el CIF de una empresa ajena.
        await EmpresaPropiaAsync(_tecImpostor.Id, "Impostor S.L.", CifSuplantado);
        // Ocultación: un Tenant TEC con su propio CIF de Tenant propietario pone en su Empresa propia el CIF del Tenant TEC
        // de Montajes Moncayo. Con Empresas."Cif" como fuente, CifTec sería ambiguo y Moncayo dejaría de aparecer.
        await EmpresaPropiaAsync(_tecOcultador.Id, "Ocultador S.L.", CifTec);
        // Una Empresa propia eliminada y otra activa: sin el predicado EstaEliminado, el Tenant tendría dos y fallaría cerrado.
        await EmpresaPropiaAsync(_tecEliminada.Id, "Eliminada S.L.", CifEliminada);
        await EmpresaPropiaAsync(_tecEliminada.Id, "Activa tras la baja S.L.", "B10380293");
        // Solo una Empresa propia, eliminada: sin el predicado EstaEliminado, se revelaría su razón social.
        await EmpresaPropiaAsync(_tecSoloEliminada.Id, "Dada de baja S.L.", CifSoloEliminada);

        await EjecutarComoPropietarioAsync($"""
            INSERT INTO "CifsPropietarioTenant" ("TenantId", "Cif") VALUES
                ('{_tce.Id}', '{CifSoloDelTce}'), ('{_tec.Id}', '{CifTec}'), ('{_otroTec.Id}', '{CifOtroTec}'),
                ('{_tecSuspendido.Id}', '{CifSuspendido}'), ('{_tecSuspendidaComercial.Id}', '{CifSuspendidaComercial}'),
                ('{_noParticipante.Id}', '{CifNoParticipante}'), ('{_tecDosPropias.Id}', '{CifDosPropias}'),
                ('{_tecAutonomo.Id}', '{DniAutonomo}'), ('{_tecAutonomoNie.Id}', '{NieAutonomo}'),
                ('{_tecPlataforma.Id}', '{CifPlataforma}'), ('{_tecOcultador.Id}', '{CifOcultador}'),
                ('{_tecEliminada.Id}', '{CifEliminada}'), ('{_tecSoloEliminada.Id}', '{CifSoloEliminada}');
            UPDATE "Tenants" SET "EsParticipanteTec" = true
             WHERE "Id" IN ('{_tce.Id}', '{_tec.Id}', '{_otroTec.Id}', '{_tecSuspendido.Id}', '{_tecSuspendidaComercial.Id}',
                            '{_tecDosPropias.Id}', '{_tecAutonomo.Id}', '{_tecAutonomoNie.Id}', '{_tecPlataforma.Id}',
                            '{_tecImpostor.Id}', '{_tecOcultador.Id}',
                            '{_tecEliminada.Id}', '{_tecSoloEliminada.Id}');
            UPDATE "Tenants" SET "Estado" = 'Suspendido' WHERE "Id" = '{_tecSuspendido.Id}';
            UPDATE "Tenants" SET "EstadoComercial" = 'Suspendida' WHERE "Id" = '{_tecSuspendidaComercial.Id}';
            UPDATE "Tenants" SET "EsPlataforma" = true WHERE "Id" = '{_tecPlataforma.Id}';
            UPDATE "ProductosContratados" SET "Estado" = 'Finalizado', "VigenteHastaUtc" = now() WHERE "TenantId" = '{_tceLineaFinalizada.Id}';
            UPDATE "ProductosContratados" SET "EstaEliminado" = true WHERE "TenantId" = '{_tceLineaEliminada.Id}';
            UPDATE "Empresas" SET "EstaEliminado" = true
             WHERE ("TenantId" = '{_tecEliminada.Id}' AND "Cif" = '{CifEliminada}') OR "TenantId" = '{_tecSoloEliminada.Id}';
            UPDATE "ProductosContratados" SET "VigenteDesdeUtc" = now() + interval '2 days' WHERE "TenantId" = '{_tceLineaFutura.Id}';
            UPDATE "Empresas" SET "ContactoSpaCorreo" = '{Contactos[0]}', "ContactoSpaTelefono" = '{Contactos[1]}',
                   "OrganizacionSpa" = '{Contactos[2]}', "TecnicoPrlNombre" = '{Contactos[3]}', "TecnicoPrlCorreo" = '{Contactos[4]}',
                   "Mutua" = '{Contactos[5]}'
             WHERE "TenantId" = '{_tec.Id}';
            """);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Con_coincidencia_devuelve_solo_razon_social_y_CIF_y_ningun_contacto()
    {
        var (columnas, filas) = await CotejarComoRuntimeAsync(_tce.Id, _gestora, CifTec);

        columnas.Should().Equal("RazonSocial", "Cif");
        // También prueba que no hay ocultación: el Tenant TEC «Ocultador» tiene CifTec en su Empresa propia, y aun así sale
        // Montajes Moncayo, porque el CIF que cuenta es el de CifsPropietarioTenant.
        filas.Should().ContainSingle().Which.Should().Equal("Montajes Moncayo S.L.", CifTec);
        // Mutación anotada: si la función devolviera un contacto o un domicilio (en lugar de una de las dos columnas o como
        // tercera), este test se pone en rojo. Los contactos de la Empresa propia del Tenant TEC están sembrados con valores
        // únicos.
        filas.SelectMany(f => f).Should().NotContain(v => v != null && Contactos.Contains(v),
            "Q-2: nunca contactos, Trabajadores ni documentos antes de que exista consentimiento del Tenant TEC");
    }

    [Theory]
    [InlineData(CifOtroTec, "Otro contratista S.L.")]
    [InlineData(CifOcultador, "Ocultador S.L.")]
    [InlineData(CifEliminada, "Activa tras la baja S.L.")]
    public async Task La_razon_social_es_la_de_la_unica_Empresa_propia_no_eliminada_del_Tenant_del_CIF(string cif, string razonSocial)
    {
        var (_, filas) = await CotejarComoRuntimeAsync(_tce.Id, _gestora, cif);

        filas.Should().ContainSingle().Which.Should().Equal(razonSocial, cif);
    }

    [Theory]
    [InlineData(CifInexistente)]
    [InlineData(CifSinTenant)]
    [InlineData(CifSuspendido)]
    [InlineData(CifSuspendidaComercial)]
    [InlineData(CifNoParticipante)]
    [InlineData(CifDosPropias)]
    [InlineData(CifSuplantado)]
    [InlineData(CifSoloDelTce)]
    [InlineData(CifSoloEliminada)]
    [InlineData(CifPlataforma)]
    [InlineData(DniAutonomo)]
    [InlineData(NieAutonomo)]
    public async Task Sin_Tenant_TEC_activo_con_ese_CIF_y_una_sola_Empresa_propia_no_devuelve_nada_y_lo_traza_como_no_encontrado(string cif)
    {
        var (_, filas) = await CotejarComoRuntimeAsync(_tce.Id, _gestora, cif);

        filas.Should().BeEmpty("fallo cerrado: un CIF sin Tenant propietario declarado (aunque una Empresa propia lo lleve), " +
            "un Tenant TEC suspendido, con la suscripción suspendida, sin marca, con dos Empresas propias o sin ninguna no " +
            "eliminada, de plataforma, de persona física (DNI o NIE) o el propio Tenant que pregunta no se revela");
        (await ContarTrazaAsync($"""
            "TenantId" = '{_tce.Id}' AND "Papel" = 'Consultante' AND "UsuarioConsultanteId" = '{_gestora}'
            AND "Cif" = '{cif}' AND NOT "Encontrado"
            """)).Should().Be(1, "también el cotejo sin coincidencia cuenta para el límite");
        (await ContarTrazaAsync("\"Papel\" = 'Consultado'")).Should().Be(0);
    }

    [Fact]
    public async Task La_traza_queda_en_el_Tenant_TCE_con_su_Usuario_y_en_el_Tenant_TEC_sin_Usuario_y_cada_uno_ve_solo_la_suya()
    {
        await CotejarComoRuntimeAsync(_tce.Id, _gestora, CifTec);

        (await ContarTrazaAsync($"""
            "TenantId" = '{_tce.Id}' AND "Papel" = 'Consultante' AND "TenantConsultanteId" = '{_tce.Id}'
            AND "UsuarioConsultanteId" = '{_gestora}' AND "Cif" = '{CifTec}' AND "Encontrado"
            """)).Should().Be(1);
        (await ContarTrazaAsync($"""
            "TenantId" = '{_tec.Id}' AND "Papel" = 'Consultado' AND "TenantConsultanteId" = '{_tce.Id}'
            AND "UsuarioConsultanteId" IS NULL AND "Cif" = '{CifTec}' AND "Encontrado"
            """)).Should().Be(1);

        (await TrazaVisibleComoRuntimeAsync(_tec.Id)).Should().Equal([(_tec.Id, "Consultado", _tce.Id)],
            "el Tenant TEC ve qué Tenant TCE cotejó su CIF, y nada más");
        (await TrazaVisibleComoRuntimeAsync(_otroTec.Id)).Should().BeEmpty("otro Tenant TEC nunca ve la traza de otro");
        (await TrazaVisibleComoRuntimeAsync(_tecOcultador.Id)).Should().BeEmpty("la fila Consultado va al Tenant del CIF declarado");
        (await TrazaVisibleComoRuntimeAsync(_tce.Id)).Should().Equal([(_tce.Id, "Consultante", _tce.Id)]);
    }

    [Fact]
    public async Task El_runtime_solo_lee_la_traza_y_no_puede_escribirla_ni_borrarla()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand("""
            SELECT has_table_privilege('cae_app_runtime', 'public."ConsultasCifInbound"', 'SELECT'),
                   has_table_privilege('cae_app_runtime', 'public."ConsultasCifInbound"', 'INSERT'),
                   has_table_privilege('cae_app_runtime', 'public."ConsultasCifInbound"', 'UPDATE'),
                   has_table_privilege('cae_app_runtime', 'public."ConsultasCifInbound"', 'DELETE'),
                   has_table_privilege('cae_app_soporte', 'public."ConsultasCifInbound"', 'SELECT'),
                   has_table_privilege('cae_app_aprovisionamiento', 'public."ConsultasCifInbound"', 'SELECT'),
                   c.relrowsecurity, c.relforcerowsecurity,
                   EXISTS (SELECT 1 FROM pg_policies p WHERE p.schemaname = 'public' AND p.tablename = 'ConsultasCifInbound'
                                                        AND p.policyname = 'aislamiento_tenant')
              FROM pg_class c WHERE c.oid = 'public."ConsultasCifInbound"'::regclass;
            """, conexion);
        await using var lector = await comando.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();
        lector.GetBoolean(0).Should().BeTrue();
        lector.GetBoolean(1).Should().BeFalse("solo la función escribe la traza: el runtime no puede inventarla");
        lector.GetBoolean(2).Should().BeFalse();
        lector.GetBoolean(3).Should().BeFalse("el runtime no puede borrar cotejos para esquivar el límite");
        lector.GetBoolean(4).Should().BeFalse();
        lector.GetBoolean(5).Should().BeFalse();
        lector.GetBoolean(6).Should().BeTrue();
        lector.GetBoolean(7).Should().BeTrue();
        lector.GetBoolean(8).Should().BeTrue();
    }

    [Fact]
    public async Task Superado_el_limite_por_Usuario_en_la_hora_rechaza_con_54000_y_otro_Usuario_del_mismo_Tenant_sigue()
    {
        await SembrarCotejosAsync(_tce.Id, _gestora, AnadeCotejoCifInbound.LimiteCotejosPorUsuarioHora, "now() - interval '50 minutes'");

        var rechazo = async () => await CotejarComoRuntimeAsync(_tce.Id, _gestora, CifTec);

        (await rechazo.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("54000");
        (await ContarTrazaAsync("\"Papel\" = 'Consultado'")).Should().Be(0, "un cotejo rechazado no llega a buscar el CIF");
        var (_, filas) = await CotejarComoRuntimeAsync(_tce.Id, Guid.NewGuid(), CifTec);
        filas.Should().ContainSingle();
    }

    [Theory]
    [InlineData(CifTec)]
    [InlineData(CifInexistente)]
    [InlineData(CifSinTenant)]
    [InlineData(CifSuspendidaComercial)]
    [InlineData(DniAutonomo)]
    public async Task Superado_el_limite_por_Usuario_el_rechazo_es_el_mismo_exista_o_no_el_CIF_y_no_deja_traza(string cif)
    {
        // IN-04: superado el límite, el rechazo (SQLSTATE, mensaje y ausencia de traza) es el mismo para un CIF con Tenant TEC,
        // uno que no existe, una Empresa de otro Tenant, un Tenant TEC suspendido o un autónomo. No fija el orden interno de la
        // función (el RAISE deshace la sentencia entera): solo que la respuesta no distingue el CIF.
        await SembrarCotejosAsync(_tce.Id, _gestora, AnadeCotejoCifInbound.LimiteCotejosPorUsuarioHora, "now() - interval '50 minutes'");
        var trazasAntes = await ContarTrazaAsync("true");

        var rechazo = async () => await CotejarComoRuntimeAsync(_tce.Id, _gestora, cif);

        var error = (await rechazo.Should().ThrowAsync<PostgresException>()).Which;
        error.SqlState.Should().Be("54000");
        error.MessageText.Should().Be("Límite de cotejos de CIF superado: vuelve a intentarlo más tarde.");
        (await ContarTrazaAsync("true")).Should().Be(trazasAntes, "un cotejo rechazado por el límite no busca, no traza y no cuenta");
    }

    [Fact]
    public async Task El_limite_por_Usuario_suma_los_cotejos_de_todos_los_Tenants_TCE_que_opera()
    {
        // Ninguno de los dos Tenants TCE llega por sí solo al límite por Usuario; juntos, sí (decisión de Chris del 2026-12-02).
        var enElPrimero = AnadeCotejoCifInbound.LimiteCotejosPorUsuarioHora / 2;
        await SembrarCotejosAsync(_tce.Id, _gestora, enElPrimero, "now() - interval '50 minutes'");
        await SembrarCotejosAsync(_otroTce.Id, _gestora, AnadeCotejoCifInbound.LimiteCotejosPorUsuarioHora - enElPrimero,
            "now() - interval '50 minutes'");

        foreach (var tenant in new[] { _tce.Id, _otroTce.Id })
        {
            var rechazo = async () => await CotejarComoRuntimeAsync(tenant, _gestora, CifTec);

            (await rechazo.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("54000");
        }
        var (_, filas) = await CotejarComoRuntimeAsync(_otroTce.Id, Guid.NewGuid(), CifTec);
        filas.Should().ContainSingle("el límite del Tenant TCE es suyo: otro Usuario del segundo Tenant TCE sigue cotejando");
    }

    [Fact]
    public async Task Un_cotejo_por_debajo_de_los_dos_limites_pasa()
    {
        // Un cotejo menos que cada límite: el umbral es «llega al límite», no «lo supera».
        await SembrarCotejosAsync(_tce.Id, _gestora, AnadeCotejoCifInbound.LimiteCotejosPorUsuarioHora - 1, "now() - interval '50 minutes'");
        await SembrarCotejosAsync(_tce.Id, null,
            AnadeCotejoCifInbound.LimiteCotejosPorTenantDia - AnadeCotejoCifInbound.LimiteCotejosPorUsuarioHora, "now() - interval '23 hours'");

        var (_, filas) = await CotejarComoRuntimeAsync(_tce.Id, _gestora, CifTec);

        filas.Should().ContainSingle();
        var rechazo = async () => await CotejarComoRuntimeAsync(_tce.Id, Guid.NewGuid(), CifTec);
        (await rechazo.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("54000",
            "con ese cotejo el Tenant TCE ha llegado a su límite del día");
    }

    [Theory]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task Fuera_de_READ_COMMITTED_recibe_25000_y_no_deja_traza(IsolationLevel aislamiento)
    {
        var rechazo = async () => await CotejarComoRuntimeAsync(_tce.Id, _gestora, CifTec, aislamiento);

        (await rechazo.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("25000",
            "con una instantánea anterior al candado, dos cotejos a la vez pasarían el límite");
        (await ContarTrazaAsync("true")).Should().Be(0);
    }

    [Fact]
    public async Task Los_cotejos_fuera_de_la_ventana_no_cuentan()
    {
        await SembrarCotejosAsync(_tce.Id, _gestora, AnadeCotejoCifInbound.LimiteCotejosPorUsuarioHora, "now() - interval '61 minutes'");

        var (_, filas) = await CotejarComoRuntimeAsync(_tce.Id, _gestora, CifTec);

        filas.Should().ContainSingle();
    }

    [Fact]
    public async Task Superado_el_limite_del_Tenant_TCE_en_el_dia_rechaza_con_54000_a_cualquier_Usuario_y_no_al_otro_Tenant_TCE()
    {
        await SembrarCotejosAsync(_tce.Id, null, AnadeCotejoCifInbound.LimiteCotejosPorTenantDia, "now() - interval '23 hours'");

        var rechazo = async () => await CotejarComoRuntimeAsync(_tce.Id, Guid.NewGuid(), CifTec);

        (await rechazo.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("54000");
        var (_, filas) = await CotejarComoRuntimeAsync(_otroTce.Id, Guid.NewGuid(), CifTec);
        filas.Should().ContainSingle("el recuento del Tenant TCE no suma los cotejos de otro Tenant TCE");
    }

    [Fact]
    public async Task Los_cotejos_del_Tenant_TCE_de_hace_mas_de_24_horas_no_cuentan()
    {
        await SembrarCotejosAsync(_tce.Id, null, AnadeCotejoCifInbound.LimiteCotejosPorTenantDia, "now() - interval '25 hours'");

        var (_, filas) = await CotejarComoRuntimeAsync(_tce.Id, Guid.NewGuid(), CifTec);

        filas.Should().ContainSingle();
    }

    [Fact]
    public async Task Un_Tenant_sin_linea_Inbound_vigente_recibe_42501_y_no_deja_traza()
    {
        // Sin ninguna línea, con solo la Outbound, y con la Inbound aún sin empezar, finalizada o eliminada.
        foreach (var tenant in new[] { _tceSinLinea.Id, _tceSoloOutbound.Id, _tceLineaFutura.Id, _tceLineaFinalizada.Id, _tceLineaEliminada.Id })
        {
            var rechazo = async () => await CotejarComoRuntimeAsync(tenant, _gestora, CifTec);

            (await rechazo.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501");
        }
        (await ContarTrazaAsync("true")).Should().Be(0);
    }

    [Theory]
    [InlineData("b10380194")]
    [InlineData("B-10380194")]
    [InlineData("B1038019")]
    [InlineData("")]
    public async Task Un_CIF_sin_normalizar_o_sin_forma_de_identificacion_fiscal_recibe_22023(string cif)
    {
        var rechazo = async () => await CotejarComoRuntimeAsync(_tce.Id, _gestora, cif);

        (await rechazo.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("22023");
    }

    [Fact]
    public async Task Sin_contexto_firmado_recibe_42501()
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand("SELECT * FROM public.app_inbound_empresa_por_cif(@cif);", conexion);
        comando.Parameters.AddWithValue("cif", CifTec);

        var rechazo = async () => await comando.ExecuteNonQueryAsync();

        (await rechazo.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501");
    }

    [Fact]
    public async Task Es_SECURITY_DEFINER_con_search_path_fijo_y_solo_la_ejecuta_el_runtime()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand($"""
            SELECT p.prosecdef, p.proconfig, p.provolatile::text, pg_get_function_identity_arguments(p.oid),
                   p.proowner = (SELECT c.relowner FROM pg_class c WHERE c.oid = 'public."Empresas"'::regclass),
                   COALESCE((SELECT bool_or(a.grantee = 0) FROM aclexplode(p.proacl) a), true),
                   has_function_privilege('cae_app_runtime', p.oid, 'EXECUTE'),
                   has_function_privilege('cae_app_soporte', p.oid, 'EXECUTE'),
                   has_function_privilege('cae_app_aprovisionamiento', p.oid, 'EXECUTE')
            FROM pg_proc p WHERE p.oid = '{Funcion}'::regprocedure;
            """, conexion);

        await using var lector = await comando.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();
        lector.GetBoolean(0).Should().BeTrue("sin SECURITY DEFINER no vería el CIF ni la Empresa propia de otro Tenant");
        lector.GetFieldValue<string[]>(1).Should().Equal(["search_path=pg_catalog, pg_temp"]);
        lector.GetString(2).Should().Be("v", "escribe la traza");
        lector.GetString(3).Should().Be("p_cif text", "solo el CIF: ningún parámetro elige el Tenant que pregunta");
        lector.GetBoolean(4).Should().BeTrue();
        lector.GetBoolean(5).Should().BeFalse("PUBLIC no la ejecuta");
        lector.GetBoolean(6).Should().BeTrue();
        lector.GetBoolean(7).Should().BeFalse("Soporte TALVEG no coteja CIF");
        lector.GetBoolean(8).Should().BeFalse();
    }

    private async Task<(List<string> Columnas, List<string?[]> Filas)> CotejarComoRuntimeAsync(Guid tenant, Guid usuario, string cif,
        IsolationLevel aislamiento = IsolationLevel.ReadCommitted)
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync(aislamiento);
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, tenantOrigenId: tenant, usuarioId: usuario,
            local: true, transaccion: transaccion);

        await using (var identidad = new NpgsqlCommand("SELECT session_user::text || '/' || current_user::text;", conexion, transaccion))
            ((string)(await identidad.ExecuteScalarAsync())!).Should().Be("cae_app_runtime/cae_app_runtime");

        var columnas = new List<string>();
        var filas = new List<string?[]>();
        await using (var comando = new NpgsqlCommand("SELECT * FROM public.app_inbound_empresa_por_cif(@cif);", conexion, transaccion))
        {
            comando.Parameters.AddWithValue("cif", cif);
            await using var lector = await comando.ExecuteReaderAsync();
            for (var i = 0; i < lector.FieldCount; i++)
                columnas.Add(lector.GetName(i));
            while (await lector.ReadAsync())
                filas.Add(Enumerable.Range(0, lector.FieldCount).Select(i => lector.IsDBNull(i) ? null : lector.GetString(i)).ToArray());
        }

        await transaccion.CommitAsync();
        return (columnas, filas);
    }

    private async Task<List<(Guid TenantId, string Papel, Guid TenantConsultanteId)>> TrazaVisibleComoRuntimeAsync(Guid tenant)
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, tenantOrigenId: tenant, usuarioId: Guid.NewGuid(),
            local: true, transaccion: transaccion);
        await using var comando = new NpgsqlCommand(
            """SELECT "TenantId", "Papel", "TenantConsultanteId" FROM public."ConsultasCifInbound" ORDER BY "Papel";""",
            conexion, transaccion);
        var filas = new List<(Guid, string, Guid)>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
            filas.Add((lector.GetGuid(0), lector.GetString(1), lector.GetGuid(2)));
        return filas;
    }

    private async Task<long> ContarTrazaAsync(string condicion)
    {
        // Identidad propietaria: ve las filas de todos los Tenants sin la RLS.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand($"""SELECT count(*) FROM public."ConsultasCifInbound" WHERE {condicion};""", conexion);
        return (long)(await comando.ExecuteScalarAsync())!;
    }

    private Task SembrarCotejosAsync(Guid tenant, Guid? usuario, int cuantos, string cuando) => EjecutarComoPropietarioAsync($"""
        INSERT INTO public."ConsultasCifInbound"
               ("Id", "TenantId", "TenantConsultanteId", "UsuarioConsultanteId", "Cif", "Papel", "Encontrado", "OcurridoEnUtc")
        SELECT gen_random_uuid(), '{tenant}', '{tenant}', {(usuario is null ? "gen_random_uuid()" : $"'{usuario}'")},
               '{CifSinTenant}', 'Consultante', false, {cuando}
          FROM generate_series(1, {cuantos});
        """);

    private async Task EmpresaPropiaAsync(Guid tenant, string razonSocial, string cif)
    {
        await using var contexto = Contexto(tenant);
        contexto.Empresas.Add(new Empresa(razonSocial, cif));
        await contexto.SaveChangesAsync();
    }

    private async Task EjecutarComoPropietarioAsync(string sql)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexion);
        await comando.ExecuteNonQueryAsync();
    }

    private static ProductoContratado LineaInbound() => Linea(LineaProductoContratado.Inbound);

    private static ProductoContratado Linea(LineaProductoContratado linea) => ProductoContratado.Contratar(linea,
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
