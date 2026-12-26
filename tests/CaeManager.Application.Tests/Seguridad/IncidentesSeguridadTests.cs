using System.Text.Json;
using CaeManager.Application.Seguridad.Incidentes;
using CaeManager.Domain.Plataforma;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Application.Tests.Seguridad;

public class VentanaDeslizantePorSujetoTests
{
    private static readonly DateTime Ahora = new(2026, 10, 26, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Hora = TimeSpan.FromHours(1);

    private static VentanaDeslizantePorSujeto Crear(bool registraEtiquetasNuevas = true) => new(registraEtiquetasNuevas);

    private static Guid Tenant(int n) => new(n, 0, 0, new byte[8]);

    [Fact]
    public void Salta_al_alcanzar_el_umbral_y_solo_una_vez_por_ventana()
    {
        var ventana = Crear();

        ventana.Sumar("u", 3_000, 5_000, Hora, Ahora).Should().BeEmpty();
        var deteccion = ventana.Sumar("u", 2_500, 5_000, Hora, Ahora.AddMinutes(10)).Should().ContainSingle("3.000 + 2.500 alcanza el umbral").Subject;
        deteccion.Suma.Should().Be(5_500);
        deteccion.EsPrimera.Should().BeTrue();
        deteccion.SumaEsMinima.Should().BeFalse();
        ventana.Sumar("u", 2_000, 5_000, Hora, Ahora.AddMinutes(20)).Should().BeEmpty("ya avisó en esta ventana");
    }

    [Fact]
    public void Lo_que_sale_de_la_ventana_deja_de_contar()
    {
        var ventana = Crear();

        ventana.Sumar("u", 4_000, 5_000, Hora, Ahora).Should().BeEmpty();
        ventana.Sumar("u", 4_000, 5_000, Hora, Ahora.AddMinutes(61)).Should().BeEmpty("las primeras 4.000 ya salieron de la ventana");
        ventana.Sumar("u", 1_000, 5_000, Hora, Ahora.AddMinutes(62)).Should().ContainSingle().Which.Suma.Should().Be(5_000);
    }

    [Fact]
    public void Tras_pasar_la_ventana_avisada_puede_volver_a_saltar()
    {
        var ventana = Crear();

        ventana.Sumar("u", 5_000, 5_000, Hora, Ahora).Should().ContainSingle();
        ventana.Sumar("u", 5_000, 5_000, Hora, Ahora.AddMinutes(61)).Should().ContainSingle().Which.EsPrimera.Should().BeTrue();
    }

    [Fact]
    public void Los_sujetos_no_se_mezclan_y_las_etiquetas_se_devuelven_distintas_y_ordenadas()
    {
        var ventana = Crear();

        ventana.Sumar("u1", 1, 3, Hora, Ahora, Tenant(2)).Should().BeEmpty();
        ventana.Sumar("u1", 1, 3, Hora, Ahora, Tenant(1)).Should().BeEmpty();
        ventana.Sumar("u2", 1, 3, Hora, Ahora, Tenant(3)).Should().BeEmpty("u2 lleva uno, no tres");
        ventana.Sumar("u1", 1, 3, Hora, Ahora, Tenant(2)).Should().ContainSingle().Which.Etiquetas.Should().Equal(Tenant(1), Tenant(2));
    }

    [Theory]
    [InlineData(0, 5)]
    [InlineData(5, 0)]
    public void Peso_o_umbral_no_positivos_no_cuentan(long peso, long umbral)
        => Crear().Sumar("u", peso, umbral, Hora, Ahora).Should().BeEmpty();

    [Fact]
    public void Una_etiqueta_nueva_tras_el_umbral_vuelve_a_saltar_aunque_la_suma_haya_bajado()
    {
        var ventana = Crear();
        ventana.Sumar("u", 99, 100, Hora, Ahora, Tenant(1)).Should().BeEmpty();
        var primera = ventana.Sumar("u", 1, 100, Hora, Ahora.AddMinutes(50), Tenant(1)).Should().ContainSingle().Subject;
        var incidente = Guid.NewGuid();
        ventana.RegistroHecho("u", primera, incidente);

        var segunda = ventana.Sumar("u", 1, 100, Hora, Ahora.AddMinutes(70), Tenant(2))
            .Should().ContainSingle("el episodio sigue abierto aunque en la ventana ya solo queden 2").Subject;

        segunda.Reclamadas.Should().Equal(Tenant(2));
        segunda.Etiquetas.Should().Equal(Tenant(2), Tenant(1));
        segunda.Suma.Should().Be(100, "la evidencia guarda la mayor suma del episodio");
        segunda.EsPrimera.Should().BeFalse();
        segunda.PrimerIncidenteId.Should().Be(incidente);
    }

    [Fact]
    public void Sin_registrar_etiquetas_nuevas_una_etiqueta_solo_es_evidencia()
    {
        var ventana = Crear(registraEtiquetasNuevas: false);
        ventana.Sumar("u", 1, 2, Hora, Ahora, Tenant(1)).Should().BeEmpty();
        ventana.Sumar("u", 1, 2, Hora, Ahora, Tenant(2)).Should().ContainSingle().Which.Etiquetas.Should().Equal(Tenant(1), Tenant(2));

        ventana.Sumar("u", 1, 2, Hora, Ahora, Tenant(3)).Should().BeEmpty();
    }

    [Fact]
    public void Un_fallo_devuelve_solo_lo_que_reclamo_esa_deteccion()
    {
        var ventana = Crear();
        ventana.Sumar("u", 5, 5, Hora, Ahora, Tenant(1)).Should().ContainSingle();
        var segunda = ventana.Sumar("u", 1, 5, Hora, Ahora, Tenant(2)).Should().ContainSingle().Subject;
        ventana.Sumar("u", 1, 5, Hora, Ahora, Tenant(2)).Should().BeEmpty("el registro de ese Tenant está en curso");

        ventana.RegistroFallido("u", segunda, Ahora.AddSeconds(30));

        ventana.Sumar("u", 1, 5, Hora, Ahora.AddSeconds(29), Tenant(3)).Should().BeEmpty("sigue en enfriamiento");
        var reintento = ventana.Sumar("u", 1, 5, Hora, Ahora.AddSeconds(30), Tenant(1)).Should().ContainSingle().Subject;
        reintento.Reclamadas.Should().Equal(Tenant(2), Tenant(3));
        reintento.EsPrimera.Should().BeFalse("la detección que abrió el episodio sí se registró");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pasada_la_ventana_se_reintenta_solo_lo_pendiente_y_con_la_hora_de_su_deteccion(bool terminaDuranteElRegistro)
    {
        var ventana = Crear();
        var primera = ventana.Sumar("u", 5, 5, Hora, Ahora, Tenant(1)).Should().ContainSingle().Subject;
        if (terminaDuranteElRegistro)
            ventana.Sumar("u", 1, 5, Hora, Ahora.AddMinutes(61), Tenant(2)).Should().BeEmpty();
        ventana.RegistroFallido("u", primera, Ahora.AddMinutes(62));

        var reintento = ventana.Sumar("u", 1, 5, Hora, Ahora.AddMinutes(63), Tenant(2)).Should().ContainSingle().Subject;

        reintento.Etiquetas.Should().Equal([Tenant(1)], "el Tenant 2 es de la ventana siguiente");
        reintento.DetectadoEnUtc.Should().Be(Ahora);
        reintento.Suma.Should().Be(5);
        reintento.EsPrimera.Should().BeTrue("lo que falló fue la detección que abría el episodio");

        ventana.Sumar("u", 1, 5, Hora, Ahora.AddMinutes(64), Tenant(3)).Should().BeEmpty("la actividad nueva no llega al umbral por sí sola");
        ventana.Sumar("u", 3, 5, Hora, Ahora.AddMinutes(65), Tenant(2)).Should().ContainSingle()
            .Which.Etiquetas.Should().Equal([Tenant(2), Tenant(3)], "el episodio siguiente no arrastra el Tenant del anterior");
    }

    [Fact]
    public void Un_episodio_nuevo_y_el_reintento_del_anterior_salen_por_separado_y_primero_el_nuevo()
    {
        var ventana = Crear();
        var primera = ventana.Sumar("u", 5, 5, Hora, Ahora, Tenant(1)).Should().ContainSingle().Subject;
        ventana.RegistroFallido("u", primera, Ahora.AddSeconds(30));

        var detecciones = ventana.Sumar("u", 5, 5, Hora, Ahora.AddMinutes(61), Tenant(2));

        detecciones.Should().HaveCount(2);
        detecciones[0].Etiquetas.Should().Equal(Tenant(2));
        detecciones[1].Etiquetas.Should().Equal(Tenant(1));
        detecciones[1].DetectadoEnUtc.Should().Be(Ahora);
    }

    [Fact]
    public void Con_la_base_caida_dos_ventanas_los_dos_episodios_se_reintentan_juntos_sin_perder_Tenants()
    {
        var ventana = Crear();
        ventana.Sumar("u", 5, 5, Hora, Ahora, Tenant(1)).Should().ContainSingle("esta se registra");
        Fallan(ventana, ventana.Sumar("u", 1, 5, Hora, Ahora.AddMinutes(1), Tenant(2)), Ahora.AddMinutes(2));
        var segundaVentana = ventana.Sumar("u", 5, 5, Hora, Ahora.AddMinutes(62), Tenant(1));
        segundaVentana.Should().HaveCount(2);
        Fallan(ventana, segundaVentana, Ahora.AddMinutes(63));

        var detecciones = ventana.Sumar("u", 5, 5, Hora, Ahora.AddMinutes(124), Tenant(3));

        detecciones.Should().HaveCount(2, "la del episodio abierto y una sola por los dos terminados");
        detecciones[0].Etiquetas.Should().Equal(Tenant(3));
        detecciones[1].Etiquetas.Should().Equal([Tenant(1), Tenant(2)],
            "el Tenant 1 falló en la segunda ventana, aunque constara en la primera");
        detecciones[1].DetectadoEnUtc.Should().Be(Ahora);
        detecciones[1].EsPrimera.Should().BeTrue("falló la detección que abría el segundo episodio");
    }

    [Fact]
    public void Lo_que_un_episodio_cede_a_otro_no_se_reintenta_dos_veces()
    {
        var ventana = Crear();
        Fallan(ventana, ventana.Sumar("u", 5, 5, Hora, Ahora, Tenant(9)), Ahora.AddMinutes(1));
        var segundaVentana = ventana.Sumar("u", 5, 5, Hora, Ahora.AddMinutes(62), Tenant(1));
        segundaVentana.Should().HaveCount(2);
        Fallan(ventana, [segundaVentana[1]], Ahora.AddMinutes(63));
        Fallan(ventana, ventana.Sumar("u", 1, 5, Hora, Ahora.AddMinutes(63), Tenant(2)), Ahora.AddMinutes(64));
        ventana.Sumar("u", 1, 5, Hora, Ahora.AddMinutes(124), Tenant(3)).Should().ContainSingle()
            .Which.Etiquetas.Should().Equal(Tenant(2), Tenant(9));

        Fallan(ventana, [segundaVentana[0]], Ahora.AddMinutes(125));

        ventana.Sumar("u", 1, 5, Hora, Ahora.AddMinutes(126), Tenant(3)).Should().ContainSingle()
            .Which.Etiquetas.Should().Equal([Tenant(1)], "el Tenant 2 ya se reintentó con el otro episodio");
    }

    [Fact]
    public void La_evidencia_de_un_episodio_cedido_a_otro_se_conserva()
    {
        var ventana = Crear(registraEtiquetasNuevas: false);
        Fallan(ventana, ventana.Sumar("u", 1, 1, Hora, Ahora, Tenant(1)), Ahora.AddMinutes(1));
        Fallan(ventana, ventana.Sumar("u", 1, 1, Hora, Ahora.AddMinutes(62), Tenant(2)), Ahora.AddMinutes(63));

        var detecciones = ventana.Sumar("u", 1, 1, Hora, Ahora.AddMinutes(124), Tenant(3));

        detecciones.Should().HaveCount(2);
        detecciones[1].Etiquetas.Should().Equal(Tenant(1), Tenant(2));
    }

    private static void Fallan(
        VentanaDeslizantePorSujeto ventana, IReadOnlyList<VentanaDeslizantePorSujeto.Deteccion> detecciones, DateTime reintentarDesde)
    {
        detecciones.Should().NotBeEmpty();
        foreach (var deteccion in detecciones)
            ventana.RegistroFallido("u", deteccion, reintentarDesde);
    }

    [Fact]
    public void Las_etiquetas_nuevas_dejan_de_saltar_una_vez_superado_el_tope_del_incidente()
    {
        var ventana = Crear();

        var saltos = Enumerable.Range(1, 500).Count(n => ventana.Sumar("u", 1, 1, Hora, Ahora, Tenant(n)).Count > 0);

        saltos.Should().Be(VentanaDeslizantePorSujeto.MaximoEtiquetas);
    }

    [Fact]
    public void Un_umbral_mayor_que_el_tope_de_entradas_se_alcanza_con_operaciones_de_peso_uno()
    {
        var ventana = Crear();
        for (var i = 1; i < 1_500; i++)
            ventana.Sumar("u", 1, 1_500, Hora, Ahora, Tenant(1)).Should().BeEmpty();

        var deteccion = ventana.Sumar("u", 1, 1_500, Hora, Ahora, Tenant(1)).Should().ContainSingle().Subject;

        deteccion.Suma.Should().Be(1_500);
        deteccion.SumaEsMinima.Should().BeFalse();
    }

    [Fact]
    public void Tras_descartar_entradas_el_recuento_se_marca_como_minimo_y_no_se_pierden_Tenants()
    {
        var ventana = Crear();
        var tope = VentanaDeslizantePorSujeto.MinimoEntradasConservadas;
        ventana.Sumar("u", 5, 5, Hora, Ahora, Tenant(9)).Should().ContainSingle();
        ventana.Sumar("u", 1, 5, Hora, Ahora.AddMinutes(30), Tenant(1)).Should().ContainSingle();
        for (var i = 0; i < tope + 500; i++)
            ventana.Sumar("u", 1, 5, Hora, Ahora.AddMinutes(40), Tenant(2));

        var siguiente = ventana.Sumar("u", 1, 5, Hora, Ahora.AddMinutes(61), Tenant(2)).Should().ContainSingle().Subject;

        siguiente.EsPrimera.Should().BeTrue();
        siguiente.Suma.Should().Be(tope);
        siguiente.SumaEsMinima.Should().BeTrue("en la ventana hubo más operaciones de las que se conservan");
        siguiente.Etiquetas.Should().Equal([Tenant(1), Tenant(2)], "el Tenant 1 sigue en la ventana aunque su entrada se descartara, y el 9 ya salió");
    }

    [Fact]
    public void Muchas_operaciones_simultaneas_reclaman_cada_etiqueta_una_sola_vez()
    {
        var ventana = Crear();
        var detecciones = new System.Collections.Concurrent.ConcurrentBag<VentanaDeslizantePorSujeto.Deteccion>();

        Parallel.For(0, 4_000, i =>
        {
            foreach (var deteccion in ventana.Sumar("u", 1, 100, Hora, Ahora, Tenant(i % 20)))
                detecciones.Add(deteccion);
        });

        detecciones.SelectMany(d => d.Reclamadas).Should().BeEquivalentTo(Enumerable.Range(0, 20).Select(Tenant));
        detecciones.Should().ContainSingle(d => d.EsPrimera);
    }
}

public class LimiteAlertasPorSujetoTests
{
    private static readonly DateTime Ahora = new(2026, 10, 26, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Hora = TimeSpan.FromHours(1);

    private readonly LimiteAlertasPorSujeto _limite = new();
    private readonly object _episodio = new();

    [Fact]
    public void Si_la_deteccion_agrupada_llega_antes_que_la_ampliacion_que_creo_el_incidente_esta_no_aplaza_su_alerta()
    {
        var incidente = Guid.NewGuid();
        Abre("u", Guid.NewGuid(), Ahora).Alertar.Should().BeTrue();

        Abre("u", incidente, Ahora.AddMinutes(1), esNuevo: false).Alertar.Should().BeFalse();

        Amplia("u", incidente, Ahora.AddMinutes(1), _episodio, tenants: 2)
            .Alertar.Should().BeTrue("una detección que abre episodio cuenta con esa alerta");
    }

    [Fact]
    public void Con_la_lista_llena_no_se_aplaza_la_alerta()
    {
        Abre("u", Guid.NewGuid(), Ahora);
        for (var i = 0; i < LimiteAlertasPorSujeto.MaximoIncidentes; i++)
            Amplia("u", Guid.NewGuid(), Ahora, _episodio, tenants: i + 2).Alertar.Should().BeFalse();

        var decision = Amplia("u", Guid.NewGuid(), Ahora, new object(), tenants: 2);

        decision.Alertar.Should().BeTrue();
        decision.SinAlertaPropia.Should().Be(LimiteAlertasPorSujeto.MaximoIncidentes);
    }

    [Fact]
    public void Un_incidente_sustituido_se_recuerda_mientras_la_base_pueda_agrupar_en_el()
    {
        var (dentro, fuera) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var (sujeto, incidente) in new[] { ("u1", dentro), ("u2", fuera) })
        {
            var episodio = new object();
            Abre(sujeto, Guid.NewGuid(), Ahora);
            Amplia(sujeto, incidente, Ahora, episodio, tenants: 2).Alertar.Should().BeFalse();
            Amplia(sujeto, Guid.NewGuid(), Ahora, episodio, tenants: 3).SinAlertaPropia.Should().Be(2);
        }
        _limite.SacarVencidas(Ahora.AddMinutes(10)).Should().HaveCount(2).And.NotContain([dentro, fuera]);

        Abre("u1", dentro, Ahora + Hora, esNuevo: false).Alertar.Should().BeTrue();

        var despues = Ahora + Hora + LimiteAlertasPorSujeto.EntreAlertas + TimeSpan.FromSeconds(1);
        Abre("u2", Guid.NewGuid(), despues)
            .SinAlertaPropia.Should().Be(0, "pasada la ventana de deduplicación, la base ya no lo devuelve");
    }

    [Fact]
    public void Otra_ampliacion_sustituye_a_la_aplazada_sin_mover_su_hora_y_la_que_sale_cuenta_para_el_limite()
    {
        var completa = Guid.NewGuid();
        Abre("u", Guid.NewGuid(), Ahora);
        Amplia("u", Guid.NewGuid(), Ahora.AddMinutes(2), _episodio, tenants: 2);
        Amplia("u", completa, Ahora.AddMinutes(8), _episodio, tenants: 4);
        Amplia("u", Guid.NewGuid(), Ahora.AddMinutes(8), _episodio, tenants: 3)
            .Alertar.Should().BeFalse("llegó más tarde, pero lleva menos Tenants que la aplazada");

        _limite.SacarVencidas(Ahora.AddMinutes(10).AddSeconds(-1)).Should().BeEmpty();
        _limite.SacarVencidas(Ahora.AddMinutes(10)).Should().Equal(completa);
        _limite.SacarVencidas(Ahora.AddMinutes(30)).Should().BeEmpty("solo había una");

        var siguiente = Guid.NewGuid();
        Abre("v", Guid.NewGuid(), Ahora.AddMinutes(30));
        Amplia("v", Guid.NewGuid(), Ahora.AddMinutes(35), new object(), tenants: 2);
        _limite.SacarVencidas(Ahora.AddMinutes(40)).Should().ContainSingle();
        Amplia("v", siguiente, Ahora.AddMinutes(45), new object(), tenants: 2).Alertar.Should().BeFalse("alertó hace cinco minutos");
        _limite.SacarVencidas(Ahora.AddMinutes(49)).Should().BeEmpty();
        _limite.SacarVencidas(Ahora.AddMinutes(50)).Should().Equal(siguiente);
    }

    [Fact]
    public void Dos_episodios_del_mismo_sujeto_tienen_cada_uno_su_alerta_aplazada_y_salen_de_una_en_una()
    {
        var (deUno, deOtro) = (Guid.NewGuid(), Guid.NewGuid());
        Abre("u", Guid.NewGuid(), Ahora);
        Amplia("u", deUno, Ahora.AddMinutes(1), _episodio, tenants: 2);
        Amplia("u", deOtro, Ahora.AddMinutes(2), new object(), tenants: 3);

        _limite.SacarVencidas(Ahora.AddMinutes(10)).Should().Equal(deOtro);
        _limite.SacarVencidas(Ahora.AddMinutes(19)).Should().BeEmpty();
        _limite.SacarVencidas(Ahora.AddMinutes(20)).Should().Equal(deUno);
        _limite.SacarVencidas(Ahora.AddMinutes(30)).Should().BeEmpty();
    }

    [Fact]
    public void Al_parar_salen_todas_las_aplazadas_sin_esperar_a_su_hora_y_una_sola_vez()
    {
        var (deUno, deOtro) = (Guid.NewGuid(), Guid.NewGuid());
        Abre("u", Guid.NewGuid(), Ahora);
        Amplia("u", deUno, Ahora.AddMinutes(1), _episodio, tenants: 2);
        Amplia("u", deOtro, Ahora.AddMinutes(1), new object(), tenants: 2);

        _limite.SacarTodas(Ahora.AddMinutes(2)).Should().BeEquivalentTo([deUno, deOtro]);
        _limite.SacarTodas(Ahora.AddMinutes(2)).Should().BeEmpty();
        _limite.SacarVencidas(Ahora.AddMinutes(10)).Should().BeEmpty();
    }

    private LimiteAlertasPorSujeto.Decision Abre(string sujeto, Guid incidente, DateTime momento, bool esNuevo = true)
        => _limite.Decidir(sujeto, new IncidenteRegistrado(incidente, esNuevo), Deteccion(esPrimera: true, new object(), 1), momento, Hora);

    private LimiteAlertasPorSujeto.Decision Amplia(string sujeto, Guid incidente, DateTime momento, object episodio, int tenants)
        => _limite.Decidir(sujeto, new IncidenteRegistrado(incidente, true), Deteccion(esPrimera: false, episodio, tenants), momento, Hora);

    private static VentanaDeslizantePorSujeto.Deteccion Deteccion(bool esPrimera, object episodio, int tenants)
        => new(Enumerable.Range(0, tenants).Select(_ => Guid.NewGuid()).ToList(), [], tenants, false, Ahora, esPrimera, null) { Serie = episodio };
}

public class EvidenciaIncidenteSeguridadTests
{
    [Fact]
    public void Serializa_solo_identificadores_recuentos_booleanos_fechas_y_enumeraciones()
    {
        var usuario = Guid.NewGuid();
        var json = new EvidenciaIncidenteSeguridad()
            .Con("usuario_id", usuario)
            .Con("filas", 5_000L)
            .Con("con_contrasena", true)
            .Con("senal", SenalIncidenteSeguridad.ExtraccionMasiva)
            .Con("momento", new DateTime(2026, 10, 26, 12, 0, 0, DateTimeKind.Utc))
            .ComoJson();

        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("usuario_id").GetString().Should().Be(usuario.ToString("D"));
        doc.RootElement.GetProperty("filas").GetInt64().Should().Be(5_000);
        doc.RootElement.GetProperty("con_contrasena").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("senal").GetString().Should().Be("ExtraccionMasiva");
        doc.RootElement.GetProperty("momento").GetString().Should().StartWith("2026-10-26T12:00:00");
    }

    [Fact]
    public void No_existe_ninguna_sobrecarga_que_acepte_texto_libre()
    {
        // La garantía de «sin datos personales en claro» es de tipos: si alguien añade
        // Con(string, string), un nombre o un correo podrían entrar en la evidencia.
        typeof(EvidenciaIncidenteSeguridad).GetMethods()
            .Where(m => m.Name == nameof(EvidenciaIncidenteSeguridad.Con))
            .SelectMany(m => m.GetParameters().Skip(1))
            .Select(p => p.ParameterType)
            .Should().NotContain(t => t == typeof(string) || t == typeof(object) || t == typeof(IEnumerable<string>));
    }

    [Theory]
    [InlineData("")]
    [InlineData("con espacio")]
    [InlineData("correo@dominio")]
    public void Rechaza_claves_que_no_son_identificadores_cortos(string clave)
        => FluentActions.Invoking(() => new EvidenciaIncidenteSeguridad().Con(clave, 1L)).Should().Throw<ArgumentException>();
}

public class SenalesIncidenteSeguridadTests
{
    private readonly RegistroFalso _registro = new();
    private readonly AlertaFalsa _alerta = new();
    private readonly RelojFijo _reloj = new(new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero));
    private readonly OpcionesIncidentesSeguridad _opciones = new();

    private SenalesIncidenteSeguridad Crear(ILogger<SenalesIncidenteSeguridad>? registro = null) => new(
        _registro, _alerta, Options.Create(_opciones), _reloj, registro ?? NullLogger<SenalesIncidenteSeguridad>.Instance);

    [Fact]
    public async Task No_he_sido_yo_abre_un_incidente_al_momento_y_encola_la_alerta()
    {
        var usuario = Guid.NewGuid();
        var tenant = Guid.NewGuid();

        await Crear().InicioSesionNoReconocidoAsync(usuario, tenant, teniaContrasena: true);

        var llamada = _registro.Llamadas.Should().ContainSingle().Subject;
        llamada.Senal.Should().Be(SenalIncidenteSeguridad.InicioSesionNoReconocido);
        llamada.Sujeto.Should().Be($"usuario:{usuario:D}");
        llamada.Tenants.Should().Equal(tenant);
        llamada.Ventana.Should().Be(TimeSpan.FromMinutes(60));
        _alerta.Encolados.Should().Equal(_registro.UltimoId);
    }

    [Fact]
    public async Task Una_deteccion_agrupada_en_un_incidente_abierto_no_vuelve_a_avisar()
    {
        _registro.SiguienteEsNuevo = false;

        await Crear().InicioSesionNoReconocidoAsync(Guid.NewGuid(), Guid.NewGuid(), teniaContrasena: false);

        _registro.Llamadas.Should().ContainSingle();
        _alerta.Encolados.Should().BeEmpty();
    }

    [Fact]
    public async Task La_exportacion_solo_registra_al_superar_el_umbral_de_filas()
    {
        var senales = Crear();
        var usuario = Guid.NewGuid();
        var tenant = Guid.NewGuid();

        await senales.ExportacionAsync(usuario, tenant, 4_999);
        _registro.Llamadas.Should().BeEmpty();

        await senales.ExportacionAsync(usuario, tenant, 1);
        var llamada = _registro.Llamadas.Should().ContainSingle().Subject;
        llamada.Senal.Should().Be(SenalIncidenteSeguridad.ExtraccionMasiva);
        llamada.Tenants.Should().Equal(tenant);
        llamada.Evidencia.Should().Contain("\"filas_exportadas_en_ventana\":5000");
    }

    [Fact]
    public async Task Los_documentos_sensibles_cuentan_uno_a_uno_con_su_propio_umbral()
    {
        _opciones.UmbralDocumentosSensibles = 3;
        var senales = Crear();
        var usuario = Guid.NewGuid();

        await senales.DocumentoSensibleAbiertoAsync(usuario, Guid.NewGuid());
        await senales.DocumentoSensibleAbiertoAsync(usuario, Guid.NewGuid());
        _registro.Llamadas.Should().BeEmpty();

        await senales.DocumentoSensibleAbiertoAsync(usuario, Guid.NewGuid());
        _registro.Llamadas.Should().ContainSingle().Which.Tenants.Should().HaveCount(3);
    }

    [Fact]
    public async Task Los_rechazos_a_otro_Tenant_registran_al_quinto_con_el_Tenant_de_origen_como_afectado()
    {
        var senales = Crear();
        var usuario = Guid.NewGuid();
        var origen = Guid.NewGuid();
        var objetivos = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToList();

        foreach (var objetivo in objetivos.Take(4))
            await senales.AccesoAOtroTenantRechazadoAsync(usuario, origen, objetivo);
        _registro.Llamadas.Should().BeEmpty();

        await senales.AccesoAOtroTenantRechazadoAsync(usuario, origen, objetivos[4]);
        var llamada = _registro.Llamadas.Should().ContainSingle().Subject;
        llamada.Senal.Should().Be(SenalIncidenteSeguridad.AccesoRepetidoAOtroTenant);
        llamada.Tenants.Should().Equal([origen],
            "los Tenants pedidos los elige quien envía la petición: si fueran los afectados, cualquiera dirigiría el aviso a Tenants ajenos");
        using var evidencia = JsonDocument.Parse(llamada.Evidencia);
        evidencia.RootElement.GetProperty("tenants_objetivo_ids").EnumerateArray().Select(e => Guid.Parse(e.GetString()!))
            .Should().BeEquivalentTo(objetivos, "los Tenants pedidos solo van a la evidencia");
    }

    [Fact]
    public async Task Si_el_registro_falla_la_ventana_se_desmarca_y_la_operacion_siguiente_lo_reintenta()
    {
        _opciones.UmbralDocumentosSensibles = 2;
        var senales = Crear();
        var usuario = Guid.NewGuid();
        await senales.DocumentoSensibleAbiertoAsync(usuario, Guid.NewGuid());

        _registro.Fallar = true;
        await senales.DocumentoSensibleAbiertoAsync(usuario, Guid.NewGuid());
        _registro.Llamadas.Should().HaveCount(1);

        _registro.Fallar = false;
        await senales.DocumentoSensibleAbiertoAsync(usuario, Guid.NewGuid());
        _registro.Llamadas.Should().HaveCount(1, "dentro del enfriamiento no se reintenta");

        _reloj.Ahora += SenalesIncidenteSeguridad.EsperaTrasFallo + TimeSpan.FromSeconds(1);
        await senales.DocumentoSensibleAbiertoAsync(usuario, Guid.NewGuid());
        _registro.Llamadas.Should().HaveCount(2, "sin desmarcar, la ventana seguiría avisada una hora y la señal se perdería");
        _alerta.Encolados.Should().ContainSingle();
    }

    [Fact]
    public async Task Un_Tenant_que_aparece_despues_de_la_deteccion_se_registra_sin_repetir_la_alerta()
    {
        _opciones.UmbralDocumentosSensibles = 2;
        var senales = Crear();
        var usuario = Guid.NewGuid();
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await senales.DocumentoSensibleAbiertoAsync(usuario, a);
        await senales.DocumentoSensibleAbiertoAsync(usuario, b);
        _registro.Llamadas.Should().ContainSingle().Which.Tenants.Should().BeEquivalentTo([a, b]);
        var primero = _registro.UltimoId;

        _registro.SiguienteEsNuevo = false;
        _reloj.Ahora += TimeSpan.FromMinutes(1);
        await senales.DocumentoSensibleAbiertoAsync(usuario, c);

        _registro.Llamadas.Should().HaveCount(2, "el tercer Tenant también tiene que recibir el aviso");
        _registro.Llamadas[1].Tenants.Should().BeEquivalentTo([a, b, c]);
        _alerta.Encolados.Should().Equal(primero);

        foreach (var conocido in new[] { a, b, c })
            await senales.DocumentoSensibleAbiertoAsync(usuario, conocido);
        _registro.Llamadas.Should().HaveCount(2, "los tres ya constan en el incidente");
    }

    [Fact]
    public async Task Una_ampliacion_que_abre_incidente_aparte_alerta_como_mucho_una_vez_cada_diez_minutos()
    {
        _opciones.UmbralDocumentosSensibles = 1;
        var capturador = new RegistroQueCapturaTodo<SenalesIncidenteSeguridad>();
        var senales = Crear(capturador);
        var usuario = Guid.NewGuid();
        await senales.DocumentoSensibleAbiertoAsync(usuario, Guid.NewGuid());
        var primero = _registro.UltimoId;
        _alerta.Encolados.Should().Equal(primero);

        _reloj.Ahora += TimeSpan.FromMinutes(9);
        await senales.DocumentoSensibleAbiertoAsync(usuario, Guid.NewGuid());
        var aplazado = _registro.UltimoId;
        _registro.Llamadas.Should().HaveCount(2, "el incidente queda registrado aunque su alerta espere");
        _alerta.Encolados.Should().Equal([primero], "hace menos de diez minutos de la alerta anterior");
        capturador.Entradas.Should().ContainSingle(e => e.Contenido.Contains("con la alerta aplazada"))
            .Which.Contenido.Should().Contain(aplazado.ToString()).And.NotContain(usuario.ToString());
        using (var evidencia = JsonDocument.Parse(_registro.Llamadas[1].Evidencia))
        {
            evidencia.RootElement.GetProperty("continua_deteccion_anterior").GetBoolean().Should().BeTrue();
            evidencia.RootElement.GetProperty("primer_incidente_id").GetGuid().Should().Be(primero);
        }

        _reloj.Ahora += TimeSpan.FromMinutes(1);
        await senales.DocumentoSensibleAbiertoAsync(usuario, Guid.NewGuid());
        _alerta.Encolados.Should().Equal(primero, _registro.UltimoId);
        capturador.Entradas.Should().ContainSingle(e => e.Contenido.Contains("siguen sin alerta propia"));

        senales.EncolarVencidas();
        senales.EncolarTodas();
        _alerta.Encolados.Should().HaveCount(2, "la última alerta ya es de un incidente con todos los Tenants del aplazado");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_cesa_la_actividad_la_alerta_aplazada_sale_a_los_diez_minutos_y_una_sola_vez(bool conUsuarioEnContexto)
    {
        _opciones.UmbralDocumentosSensibles = 1;
        if (conUsuarioEnContexto)
            SimularAgrupacionDeLaBase(); // sin usuario, cada registro abre su incidente
        var senales = Crear();
        var usuario = Guid.NewGuid();
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await senales.DocumentoSensibleAbiertoAsync(usuario, a);
        var primero = _registro.UltimoId;
        _usuarioDelContexto = 2;
        _reloj.Ahora += TimeSpan.FromMinutes(4);
        await senales.DocumentoSensibleAbiertoAsync(usuario, b);
        _reloj.Ahora += TimeSpan.FromMinutes(2);
        await senales.DocumentoSensibleAbiertoAsync(usuario, c);
        var ultimo = _registro.UltimoId;
        _registro.Llamadas[^1].Tenants.Should().BeEquivalentTo([a, b, c]);

        _reloj.Ahora += TimeSpan.FromMinutes(4) - TimeSpan.FromSeconds(1);
        senales.EncolarVencidas();
        _alerta.Encolados.Should().Equal([primero], "aún no han pasado diez minutos de la primera");

        _reloj.Ahora += TimeSpan.FromSeconds(1);
        senales.EncolarVencidas();
        _alerta.Encolados.Should().Equal([primero, ultimo], "sale sin que haya más actividad, y por el incidente que lleva los tres Tenants");

        _reloj.Ahora += TimeSpan.FromHours(3);
        senales.EncolarVencidas();
        senales.EncolarTodas();
        _alerta.Encolados.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task En_una_parada_ordenada_la_alerta_aplazada_sale_sin_esperar(bool conUsuarioEnContexto)
    {
        _opciones.UmbralDocumentosSensibles = 1;
        if (conUsuarioEnContexto)
            SimularAgrupacionDeLaBase();
        var senales = Crear();
        var usuario = Guid.NewGuid();
        await senales.DocumentoSensibleAbiertoAsync(usuario, Guid.NewGuid());
        var primero = _registro.UltimoId;
        _usuarioDelContexto = 2;
        await senales.DocumentoSensibleAbiertoAsync(usuario, Guid.NewGuid());
        _alerta.Encolados.Should().Equal(primero);

        senales.EncolarTodas();
        senales.EncolarTodas();

        _alerta.Encolados.Should().Equal(primero, _registro.UltimoId);
    }

    [Fact]
    public async Task Un_primer_registro_fallido_no_consume_el_limite_y_su_reintento_alerta()
    {
        _opciones.UmbralDocumentosSensibles = 1;
        var senales = Crear();
        var usuario = Guid.NewGuid();
        _registro.Fallar = true;
        await senales.DocumentoSensibleAbiertoAsync(usuario, Guid.NewGuid());
        _alerta.Encolados.Should().BeEmpty();

        _registro.Fallar = false;
        _reloj.Ahora += SenalesIncidenteSeguridad.EsperaTrasFallo;
        await senales.DocumentoSensibleAbiertoAsync(usuario, Guid.NewGuid());

        _alerta.Encolados.Should().Equal(_registro.UltimoId);
        _registro.Llamadas[1].Evidencia.Should().NotContain("continua_deteccion_anterior");
    }

    [Fact]
    public async Task El_episodio_siguiente_alerta_del_incidente_en_que_se_agrupa_si_quedo_sin_alerta_propia()
    {
        _opciones.UmbralDocumentosSensibles = 1;
        SimularAgrupacionDeLaBase();
        var senales = Crear();
        var usuario = Guid.NewGuid();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());

        _usuarioDelContexto = 1;
        await senales.DocumentoSensibleAbiertoAsync(usuario, a);
        var primero = _registro.UltimoId;

        _reloj.Ahora += TimeSpan.FromMinutes(5);
        _usuarioDelContexto = 2;
        await senales.DocumentoSensibleAbiertoAsync(usuario, b);
        var segundo = _registro.UltimoId;
        segundo.Should().NotBe(primero);
        _alerta.Encolados.Should().Equal(primero);

        _reloj.Ahora += TimeSpan.FromMinutes(56);
        await senales.DocumentoSensibleAbiertoAsync(usuario, b);

        _registro.UltimoId.Should().Be(segundo, "la base agrupa el episodio nuevo en el incidente de T+5");
        _alerta.Encolados.Should().Equal(primero, segundo);
    }

    [Fact]
    public async Task La_otra_ventana_de_la_misma_senal_alerta_del_incidente_que_quedo_sin_alerta_propia()
    {
        _opciones.UmbralDocumentosSensibles = 1;
        SimularAgrupacionDeLaBase();
        var senales = Crear();
        var usuario = Guid.NewGuid();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());

        _usuarioDelContexto = 1;
        await senales.DocumentoSensibleAbiertoAsync(usuario, a);
        var primero = _registro.UltimoId;
        _reloj.Ahora += TimeSpan.FromMinutes(5);
        _usuarioDelContexto = 2;
        await senales.DocumentoSensibleAbiertoAsync(usuario, b);
        var segundo = _registro.UltimoId;
        _alerta.Encolados.Should().Equal(primero);

        _reloj.Ahora += TimeSpan.FromMinutes(2);
        await senales.ExportacionAsync(usuario, b, 5_000);

        _registro.UltimoId.Should().Be(segundo);
        _alerta.Encolados.Should().Equal([primero, segundo], "exportaciones y documentos comparten la señal y el estado de alertas");

        await senales.ExportacionAsync(usuario, a, 1);
        _reloj.Ahora += LimiteAlertasPorSujeto.EntreAlertas;
        senales.EncolarVencidas();
        _alerta.Encolados.Should().HaveCount(2, "ese incidente ya alertó, y con eso se cancela su alerta aplazada");
    }

    [Fact]
    public async Task La_exportacion_registra_tambien_un_Tenant_posterior_a_la_deteccion()
    {
        var senales = Crear();
        var usuario = Guid.NewGuid();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());

        await senales.ExportacionAsync(usuario, a, 5_000);
        await senales.ExportacionAsync(usuario, b, 1);

        _registro.Llamadas.Should().HaveCount(2);
        _registro.Llamadas[1].Tenants.Should().BeEquivalentTo([a, b]);
    }

    [Fact]
    public async Task Si_falla_el_registro_de_un_Tenant_posterior_lo_reintenta_el_suceso_siguiente()
    {
        _opciones.UmbralDocumentosSensibles = 1;
        var senales = Crear();
        var usuario = Guid.NewGuid();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        await senales.DocumentoSensibleAbiertoAsync(usuario, a);

        _registro.Fallar = true;
        await senales.DocumentoSensibleAbiertoAsync(usuario, b);
        _registro.Llamadas.Should().HaveCount(2);

        _registro.Fallar = false;
        _registro.SiguienteEsNuevo = false;
        _reloj.Ahora += SenalesIncidenteSeguridad.EsperaTrasFallo;
        await senales.DocumentoSensibleAbiertoAsync(usuario, a);

        _registro.Llamadas.Should().HaveCount(3, "el Tenant cuyo registro falló sigue pendiente, aunque el suceso sea de otro");
        _registro.Llamadas[2].Tenants.Should().BeEquivalentTo([a, b]);
        await senales.DocumentoSensibleAbiertoAsync(usuario, b);
        _registro.Llamadas.Should().HaveCount(3, "el reintento ya lo registró");
        _alerta.Encolados.Should().ContainSingle();
    }

    [Fact]
    public async Task Una_ventana_nueva_empieza_de_cero()
    {
        _opciones.UmbralDocumentosSensibles = 2;
        var senales = Crear();
        var usuario = Guid.NewGuid();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        await senales.DocumentoSensibleAbiertoAsync(usuario, a);
        await senales.DocumentoSensibleAbiertoAsync(usuario, a);
        _registro.Llamadas.Should().ContainSingle();

        _reloj.Ahora += TimeSpan.FromMinutes(_opciones.MinutosVentanaExtraccion + 1);
        await senales.DocumentoSensibleAbiertoAsync(usuario, b);
        _registro.Llamadas.Should().ContainSingle("por debajo del umbral, un Tenant nuevo no registra nada");

        await senales.DocumentoSensibleAbiertoAsync(usuario, b);
        _registro.Llamadas.Should().HaveCount(2);
        _registro.Llamadas[1].Tenants.Should().Equal([b], "el Tenant de la ventana anterior no se arrastra");
    }

    [Fact]
    public async Task El_Tenant_que_supera_el_tope_viaja_en_la_llamada_para_que_la_base_marque_la_lista_truncada()
    {
        _opciones.UmbralDocumentosSensibles = 1;
        var senales = Crear();
        var usuario = Guid.NewGuid();
        var tenants = Enumerable.Range(1, 60).Select(n => new Guid(n, 0, 0, new byte[8])).ToList();

        foreach (var tenant in tenants)
            await senales.DocumentoSensibleAbiertoAsync(usuario, tenant);

        _registro.Llamadas.Should().HaveCount(VentanaDeslizantePorSujeto.MaximoEtiquetas);
        _registro.Llamadas[^1].Tenants.Should().HaveCount(IncidenteSeguridadSospechado.MaximoTenantsAfectados)
            .And.Contain(tenants[VentanaDeslizantePorSujeto.MaximoEtiquetas - 1]);
    }

    [Fact]
    public async Task Pedir_mas_Tenants_ajenos_tras_la_deteccion_no_vuelve_a_registrar()
    {
        var senales = Crear();
        var usuario = Guid.NewGuid();
        var origen = Guid.NewGuid();

        for (var i = 0; i < 20; i++)
            await senales.AccesoAOtroTenantRechazadoAsync(usuario, origen, Guid.NewGuid());

        _registro.Llamadas.Should().ContainSingle().Which.Tenants.Should().Equal(origen);
    }

    [Fact]
    public async Task Mas_de_cincuenta_Tenants_se_cortan_y_la_evidencia_guarda_el_total()
    {
        _opciones.UmbralDocumentosSensibles = 60;
        var senales = Crear();
        var usuario = Guid.NewGuid();

        for (var i = 0; i < 60; i++)
            await senales.DocumentoSensibleAbiertoAsync(usuario, Guid.NewGuid());

        var llamada = _registro.Llamadas.Should().ContainSingle().Subject;
        llamada.Tenants.Should().HaveCount(IncidenteSeguridadSospechado.MaximoTenantsAfectados);
        llamada.Evidencia.Should().Contain("\"tenants_afectados_total\":60");
    }

    [Theory]
    [InlineData(0, 300, 5, null)]
    [InlineData(5_000, -1, 5, null)]
    [InlineData(5_000, 300, 0, null)]
    [InlineData(5_000, 300, 5, "http://alertas.example/token")]
    [InlineData(5_000, 300, 5, "alertas.example/token")]
    public void La_configuracion_rechaza_umbrales_no_positivos_y_una_url_de_alerta_sin_https(
        int filas, int documentos, int rechazos, string? url)
        => new OpcionesIncidentesSeguridad
        {
            UmbralFilasExportadas = filas,
            UmbralDocumentosSensibles = documentos,
            UmbralRechazosOtroTenant = rechazos,
            UrlAlertaSaliente = url,
        }.Validar().Should().NotBeEmpty();

    [Fact]
    public void La_configuracion_por_defecto_y_una_url_https_son_validas()
    {
        new OpcionesIncidentesSeguridad().Validar().Should().BeEmpty();
        new OpcionesIncidentesSeguridad { UrlAlertaSaliente = "https://alertas.example/token" }.Validar().Should().BeEmpty();
    }

    [Fact]
    public async Task Un_fallo_al_registrar_no_llega_a_la_operacion_que_disparo_la_senal()
    {
        _registro.Fallar = true;
        var usuarioId = Guid.NewGuid();
        var registro = new RegistroQueCapturaTodo<SenalesIncidenteSeguridad>();

        await FluentActions.Awaiting(() => Crear(registro).InicioSesionNoReconocidoAsync(usuarioId, Guid.NewGuid(), true))
            .Should().NotThrowAsync();
        _alerta.Encolados.Should().BeEmpty();
        registro.DebeEstarLimpioDeDatosPersonales("persona@ejemplo.test", usuarioId.ToString());
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error).Which.Contenido.Should()
            .Contain("No se pudo registrar el incidente de seguridad de la señal InicioSesionNoReconocido.")
            .And.Contain("Senal=InicioSesionNoReconocido").And.Contain("Diagnostico=InvalidOperationException");
    }

    [Fact]
    public async Task Cancelar_la_peticion_no_impide_registrar_la_senal()
    {
        using var cancelada = new CancellationTokenSource();
        await cancelada.CancelAsync();

        await Crear().InicioSesionNoReconocidoAsync(Guid.NewGuid(), Guid.NewGuid(), true, cancelada.Token);

        _registro.Llamadas.Should().ContainSingle().Which.TokenCancelado.Should().BeFalse();
    }

    [Fact]
    public void El_enlace_de_la_alerta_apunta_a_la_pagina_de_Plataforma_del_incidente()
    {
        var id = Guid.Parse("11111111-2222-3333-4444-555555555555");

        new OpcionesIncidentesSeguridad().EnlaceIncidente(id).Should().Be("/plataforma/incidentes/11111111-2222-3333-4444-555555555555");
        new OpcionesIncidentesSeguridad { UrlBasePlataforma = "https://app.example/" }.EnlaceIncidente(id)
            .Should().Be("https://app.example/plataforma/incidentes/11111111-2222-3333-4444-555555555555");
    }

    private int _usuarioDelContexto;

    /// <summary>
    /// Imita la agrupación de la función de registro: misma señal, mismo sujeto y mismo usuario del
    /// contexto, con el incidente detectado dentro de la ventana de deduplicación.
    /// </summary>
    private void SimularAgrupacionDeLaBase()
    {
        var abiertos = new List<(SenalIncidenteSeguridad Senal, string Sujeto, int Contexto, DateTimeOffset Detectado, Guid Id)>();
        _registro.Resolver = llamada =>
        {
            var existente = abiertos.LastOrDefault(i => i.Senal == llamada.Senal && i.Sujeto == llamada.Sujeto
                && i.Contexto == _usuarioDelContexto && i.Detectado >= _reloj.Ahora - llamada.Ventana);
            if (existente.Id != Guid.Empty)
                return new IncidenteRegistrado(existente.Id, false);
            var id = Guid.NewGuid();
            abiertos.Add((llamada.Senal, llamada.Sujeto, _usuarioDelContexto, _reloj.Ahora, id));
            return new IncidenteRegistrado(id, true);
        };
    }

    private sealed record Llamada(SenalIncidenteSeguridad Senal, string Sujeto, IReadOnlyCollection<Guid> Tenants, string Evidencia, TimeSpan Ventana, bool TokenCancelado);

    private sealed class RegistroFalso : IRegistroIncidentesSeguridad
    {
        public List<Llamada> Llamadas { get; } = [];
        public bool SiguienteEsNuevo { get; set; } = true;
        public bool Fallar { get; set; }
        public Func<Llamada, IncidenteRegistrado>? Resolver { get; set; }
        public Guid UltimoId { get; private set; }

        public Task<IncidenteRegistrado> RegistrarAsync(
            SenalIncidenteSeguridad senal, string sujetoClave, IReadOnlyCollection<Guid> tenantsAfectados,
            EvidenciaIncidenteSeguridad evidencia, TimeSpan ventanaDeduplicacion, CancellationToken ct = default)
        {
            Llamadas.Add(new Llamada(senal, sujetoClave, tenantsAfectados, evidencia.ComoJson(), ventanaDeduplicacion, ct.IsCancellationRequested));
            if (Fallar)
                throw new InvalidOperationException("Registro fallido para persona@ejemplo.test");
            var resultado = Resolver?.Invoke(Llamadas[^1]) ?? new IncidenteRegistrado(Guid.NewGuid(), SiguienteEsNuevo);
            UltimoId = resultado.IncidenteId;
            return Task.FromResult(resultado);
        }
    }

    private sealed class AlertaFalsa : IAlertaIncidenteSeguridad
    {
        public List<Guid> Encolados { get; } = [];
        public void Encolar(Guid incidenteId) => Encolados.Add(incidenteId);
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; } = ahora;

        public override DateTimeOffset GetUtcNow() => Ahora;
    }
}
