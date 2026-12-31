using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Plataforma;
using CaeManager.Infrastructure.Inbound;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace CaeManager.IntegrationTests.Inbound.CredencialesAcceso;

/// <summary>
/// AF-03: la firma de la credencial de acceso. Lo que se prueba es la propiedad de seguridad (un token alterado, de otra
/// clave, de un <c>kid</c> desconocido, de serie antigua o vencido no autoriza), no la forma del código. Todo falla
/// cerrado: <see cref="IFirmanteCredencialAcceso.Verificar"/> devuelve <c>null</c> sin decir por qué.
/// </summary>
public sealed class FirmanteCredencialAccesoTests : IDisposable
{
    private static readonly Guid CredencialId = Guid.Parse("1111111a-2222-3333-4444-55555555555b");
    private static readonly Guid Centro1 = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Centro2 = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid Centro3 = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003");

    private readonly string _directorio = Path.Combine(Path.GetTempPath(), "llavero-" + Guid.NewGuid().ToString("N"));
    private readonly IDataProtectionProvider _proteccion = new EphemeralDataProtectionProvider();

    public void Dispose()
    {
        if (Directory.Exists(_directorio))
            Directory.Delete(_directorio, recursive: true);
    }

    private string Fichero => Path.Combine(_directorio, "llavero.json");

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; } = ahora;
        public override DateTimeOffset GetUtcNow() => Ahora;
    }

    private readonly RelojFijo _reloj = new(new DateTimeOffset(2026, 11, 18, 0, 0, 0, TimeSpan.Zero));

    private FirmanteCredencialAcceso Crear(string? fichero = null, IDataProtectionProvider? proteccion = null, int tope = 3) =>
        new(new LlaveroCredencialAcceso(fichero ?? Fichero, proteccion ?? _proteccion),
            Options.Create(new OpcionesFirmaCredencialAcceso { MaxCentrosPorToken = tope }), _reloj);

    private static CredencialParaFirmar Credencial(int serie = 3, params Guid[] centros) =>
        new(CredencialId, serie,
            (centros.Length == 0 ? [Centro1] : centros)
                .Select(c => new CentroConFechaMaxima(c, new DateOnly(2026, 12, 31))).ToList());

    private static string UnToken(FirmanteCredencialAcceso f, int serie = 3) => f.Firmar(Credencial(serie)).Single();

    [Fact]
    public void Firmar_y_verificar_devuelve_el_mismo_contenido_y_sin_datos_personales()
    {
        var f = Crear();
        var token = UnToken(f);

        token.Should().MatchRegex(@"^v1\.[0-9a-f]{16}\.[0-9a-f]{32}\.3\.[0-9a-f]{32}:20261231\.[A-Za-z0-9_-]{86}$");

        var verificada = f.Verificar(token);
        verificada.Should().NotBeNull();
        verificada!.CredencialId.Should().Be(CredencialId);
        verificada.Serie.Should().Be(3);
        verificada.Centros.Should().ContainSingle().Which.Should().Be(new CentroConFechaMaxima(Centro1, new DateOnly(2026, 12, 31)));
        verificada.Admite(Centro1, new DateOnly(2026, 12, 31), serieVigente: 3).Should().BeTrue();
    }

    [Fact]
    public void La_firma_es_P1363_y_se_verifica_con_la_clave_publica_SPKI_sin_el_llavero()
    {
        // Lo mismo que hará WebCrypto en el lector (AF-12b): importar el SPKI y verificar r‖s sobre los bytes UTF-8.
        var f = Crear();
        var token = UnToken(f);
        var publica = f.ClavesPublicasVigentes().Single();

        var ultimoPunto = token.LastIndexOf('.');
        var cuerpo = Encoding.UTF8.GetBytes(token[..ultimoPunto]);
        var firma = FormatoTokenCredencial.DesdeBase64Url(token[(ultimoPunto + 1)..])!;

        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publica.SpkiBase64), out _);
        ecdsa.KeySize.Should().Be(256);
        firma.Should().HaveCount(64);
        ecdsa.VerifyData(cuerpo, firma, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
            .Should().BeTrue();
    }

    [Fact]
    public void Un_token_con_cualquier_caracter_cambiado_no_verifica()
    {
        var f = Crear();
        var token = UnToken(f);

        // Cambiar un solo carácter en cada posición: cuerpo, separadores y firma (incluidos los bits sobrantes del
        // último carácter base64url, que sin el análisis canónico darían la misma firma).
        for (var i = 0; i < token.Length; i++)
        {
            var alterado = new StringBuilder(token) { [i] = token[i] == 'a' ? 'b' : 'a' }.ToString();
            f.Verificar(alterado).Should().BeNull($"la posición {i} alterada no puede verificar");
        }
    }

    [Fact]
    public void Un_token_con_un_bit_cambiado_en_los_bytes_de_la_firma_no_verifica()
    {
        var f = Crear();
        var token = UnToken(f);
        var punto = token.LastIndexOf('.');
        var firma = FormatoTokenCredencial.DesdeBase64Url(token[(punto + 1)..])!;

        for (var bit = 0; bit < firma.Length * 8; bit += 7)
        {
            var copia = (byte[])firma.Clone();
            copia[bit / 8] ^= (byte)(1 << (bit % 8));
            f.Verificar(token[..(punto + 1)] + FormatoTokenCredencial.Base64Url(copia)).Should().BeNull();
        }
    }

    [Fact]
    public void Un_token_emitido_con_otra_clave_no_verifica()
    {
        var f = Crear();
        var ajeno = Crear(Path.Combine(_directorio, "otro.json"));
        var tokenAjeno = UnToken(ajeno);

        f.Verificar(tokenAjeno).Should().BeNull();

        // Y aun con el kid de la clave legítima: la firma es de otra.
        UnToken(f); // asegura que existe la clave activa.
        var kidLegitimo = f.ClavesPublicasVigentes().Single().Kid;
        var partes = tokenAjeno.Split('.');
        partes[1] = kidLegitimo;
        f.Verificar(string.Join('.', partes)).Should().BeNull();
    }

    [Fact]
    public void Un_kid_desconocido_no_verifica()
    {
        var f = Crear();
        var token = UnToken(f);
        var partes = token.Split('.');
        partes[1] = "0123456789abcdef";
        f.Verificar(string.Join('.', partes)).Should().BeNull();
    }

    [Fact]
    public void Sin_llavero_creado_no_se_crea_uno_al_verificar()
    {
        var f = Crear();
        var tokenDeOtro = UnToken(Crear(Path.Combine(_directorio, "otro.json")));

        f.Verificar(tokenDeOtro).Should().BeNull();
        File.Exists(Fichero).Should().BeFalse("verificar no debe crear claves");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("basura")]
    [InlineData("v2.a.b.c.d.e")]
    [InlineData("v1.0123456789abcdef.x.3.y.z")]
    public void Un_token_mal_formado_no_verifica(string? token) =>
        Crear().Verificar(token).Should().BeNull();

    [Fact]
    public void Un_token_no_canonico_no_verifica_aunque_el_contenido_sea_el_mismo()
    {
        var f = Crear();
        var token = UnToken(f);
        var partes = token.Split('.');

        partes[2] = partes[2].ToUpperInvariant(); // mismo Guid, otra cadena
        f.Verificar(string.Join('.', partes)).Should().BeNull();

        partes = token.Split('.');
        partes[3] = "03"; // misma serie con cero a la izquierda
        f.Verificar(string.Join('.', partes)).Should().BeNull();
    }

    [Fact]
    public void Una_serie_antigua_no_se_admite()
    {
        var f = Crear();
        var verificada = f.Verificar(UnToken(f, serie: 3))!;

        verificada.Admite(Centro1, new DateOnly(2026, 12, 1), serieVigente: 3).Should().BeTrue();
        verificada.Admite(Centro1, new DateOnly(2026, 12, 1), serieVigente: 4).Should().BeFalse("la serie 3 quedó invalidada");
        verificada.Admite(Centro1, new DateOnly(2026, 12, 1), serieVigente: 2).Should().BeFalse();
    }

    [Fact]
    public void Una_fecha_maxima_vencida_o_un_Centro_ausente_no_se_admiten()
    {
        var f = Crear();
        var verificada = f.Verificar(UnToken(f))!;

        verificada.Admite(Centro1, new DateOnly(2026, 12, 31), 3).Should().BeTrue();
        verificada.Admite(Centro1, new DateOnly(2027, 1, 1), 3).Should().BeFalse();
        verificada.Admite(Centro2, new DateOnly(2026, 12, 1), 3).Should().BeFalse();
    }

    [Fact]
    public void Un_token_vencido_con_su_clave_vigente_sigue_verificando_para_la_salida_de_DI_4()
    {
        // DI-4 necesita que Verificar no filtre por fecha: la caducidad la decide Admite, no la firma, y la salida sobre la
        // entrada abierta solo pide que el token cubra el Centro (Cubre).
        var f = Crear();
        // El reloj del test es fijo (2026-11-18 UTC): el día es esa fecha, no la del reloj real. Se escribe tal cual porque la
        // regla RelojUtcComoHoyEnTestsCongeladoTests prohíbe sacar «hoy» del reloj UTC en IntegrationTests, también del falso.
        var hoy = new DateOnly(2026, 11, 18);
        var vencido = f.Firmar(new CredencialParaFirmar(CredencialId, 3, [new CentroConFechaMaxima(Centro1, hoy.AddDays(-1))])).Single();

        var verificada = f.Verificar(vencido);

        verificada.Should().NotBeNull("la clave que lo firmó sigue en el llavero");
        verificada!.Admite(Centro1, hoy, 3).Should().BeFalse();
        verificada.Cubre(Centro1).Should().BeTrue();
    }

    [Fact]
    public void Con_los_Centros_bajo_el_tope_sale_un_solo_token_y_por_encima_uno_por_Centro()
    {
        var f = Crear(tope: 2);

        var uno = f.Firmar(Credencial(3, Centro1, Centro2));
        uno.Should().ContainSingle();
        f.Verificar(uno[0])!.Centros.Select(c => c.CentroId).Should().BeEquivalentTo([Centro1, Centro2]);

        var varios = f.Firmar(Credencial(3, Centro1, Centro2, Centro3));
        varios.Should().HaveCount(3);
        varios.Select(t => f.Verificar(t)!.Centros.Single().CentroId).Should().BeEquivalentTo([Centro1, Centro2, Centro3]);
    }

    [Fact]
    public void Firmar_rechaza_datos_invalidos()
    {
        var f = Crear();
        f.Invoking(x => x.Firmar(new CredencialParaFirmar(Guid.Empty, 1, [new(Centro1, new DateOnly(2026, 1, 1))])))
            .Should().Throw<ArgumentException>();
        f.Invoking(x => x.Firmar(new CredencialParaFirmar(CredencialId, 0, [new(Centro1, new DateOnly(2026, 1, 1))])))
            .Should().Throw<ArgumentException>();
        f.Invoking(x => x.Firmar(new CredencialParaFirmar(CredencialId, 1, [])))
            .Should().Throw<ArgumentException>();
        f.Invoking(x => x.Firmar(new CredencialParaFirmar(CredencialId, 1,
                [new(Centro1, new DateOnly(2026, 1, 1)), new(Centro1, new DateOnly(2026, 2, 1))])))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void La_rotacion_conserva_la_anterior_30_dias_despues_de_su_ultima_fecha_maxima_y_la_retira_despues()
    {
        var f = Crear();
        var t0 = UnToken(f); // fecha máxima 2026-12-31
        var kid0 = f.ClavesPublicasVigentes().Single().Kid;

        f.Rotar();
        var t1 = UnToken(f);
        f.ClavesPublicasVigentes().Should().HaveCount(2);
        f.ClavesPublicasVigentes().Single(c => c.Activa).Kid.Should().NotBe(kid0);
        f.Verificar(t0).Should().NotBeNull("la clave anterior sigue verificando");
        f.Verificar(t1).Should().NotBeNull();

        // Una segunda rotación NO retira la clave de t0: su fecha máxima (2026-12-31) no ha vencido.
        f.Rotar();
        f.ClavesPublicasVigentes().Should().HaveCount(3);
        f.Verificar(t0).Should().NotBeNull("sus credenciales siguen vivas");
        f.Verificar(t1).Should().NotBeNull();

        // Pasada la fecha máxima, la clave retirada sigue verificando 30 días (DECISION_LOG 2026-11-25), solo para que la
        // salida de DI-4 con el token caducado siga registrándose: Admite ya lo rechaza por la fecha.
        _reloj.Ahora = new DateTimeOffset(2027, 1, 30, 12, 0, 0, TimeSpan.Zero);
        f.Rotar();
        var caducado = f.Verificar(t0);
        caducado.Should().NotBeNull("el 30 de enero es el último día de los 30 posteriores a su fecha máxima");
        caducado!.Admite(Centro1, new DateOnly(2027, 1, 30), 3).Should().BeFalse("ya no entra");
        caducado.Cubre(Centro1).Should().BeTrue("sí sale, sobre la entrada abierta de esa credencial");

        // Desde el día siguiente deja de verificar aunque nadie rote, y la siguiente rotación la borra del llavero.
        _reloj.Ahora = new DateTimeOffset(2027, 1, 31, 0, 0, 0, TimeSpan.Zero);
        f.Verificar(t0).Should().BeNull("vencido el plazo, la clave de t0 ya no verifica ningún token, tampoco el caducado de la salida de DI-4");
        f.Verificar(t1).Should().BeNull();
        f.Rotar();
        LeerClavesDelFichero().Select(c => c.GetProperty("Kid").GetString()).Should().NotContain(kid0);
    }

    [Fact]
    public void Al_pasar_a_anterior_la_clave_pierde_su_privada_del_disco()
    {
        var f = Crear();
        UnToken(f);
        f.Rotar();

        var claves = LeerClavesDelFichero();
        claves.Should().HaveCount(2);
        claves.Count(c => c.GetProperty("PrivadaProtegida").GetString() != "").Should().Be(1);
    }

    [Fact]
    public void Dos_procesos_sobre_el_mismo_fichero_comparten_clave_y_ven_la_rotacion_del_otro()
    {
        var a = Crear();
        var b = Crear(); // otra instancia = otro proceso: caché propia, mismo fichero.

        b.Verificar(UnToken(Crear(Path.Combine(_directorio, "otro.json")))).Should().BeNull(); // b cachea «sin fichero»
        var tokenA = UnToken(a);
        b.Verificar(tokenA).Should().NotBeNull("b recarga el fichero que escribió a");
        UnToken(b); // b firma con la clave de a, no crea otra
        b.ClavesPublicasVigentes().Should().ContainSingle();

        a.RotarDeEmergencia(a.NuevoKid(), new(a.ClavesPublicasVigentes().Single(c => c.Activa).Kid));
        b.Verificar(tokenA).Should().BeNull("la emergencia de a vale para b");
        b.Rotar();
        b.Verificar(tokenA).Should().BeNull("la clave comprometida no vuelve por una caché vieja");
    }

    [Fact]
    public void Un_llavero_con_entradas_nulas_o_sin_kid_falla_cerrado_sin_excepcion_al_verificar()
    {
        Directory.CreateDirectory(_directorio);
        var token = UnToken(Crear(Path.Combine(_directorio, "otro.json")));
        foreach (var contenido in new[] { "{\"Version\":1,\"Claves\":[null]}", "{\"Version\":1,\"Claves\":[{\"Activa\":true}]}" })
        {
            File.WriteAllText(Fichero, contenido);
            Crear().Verificar(token).Should().BeNull();
        }
    }

    [Fact]
    public void Las_firmas_emitidas_tienen_s_baja_y_la_variante_s_alta_no_verifica()
    {
        var f = Crear();
        for (var i = 0; i < 40; i++)
        {
            var token = UnToken(f);
            var punto = token.LastIndexOf('.');
            var firma = FormatoTokenCredencial.DesdeBase64Url(token[(punto + 1)..])!;
            FormatoTokenCredencial.TieneSAlta(firma).Should().BeFalse();

            // (r, n−s): matemáticamente válida en ECDSA, pero no la aceptamos.
            var n = System.Numerics.BigInteger.Parse("0FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551",
                System.Globalization.NumberStyles.HexNumber);
            var s = new System.Numerics.BigInteger(firma.AsSpan(32, 32), isUnsigned: true, isBigEndian: true);
            var alta = (byte[])firma.Clone();
            Array.Clear(alta, 32, 32);
            var bytes = (n - s).ToByteArray(isUnsigned: true, isBigEndian: true);
            bytes.CopyTo(alta, 64 - bytes.Length);
            f.Verificar(token[..(punto + 1)] + FormatoTokenCredencial.Base64Url(alta)).Should().BeNull();
        }
    }

    [Fact]
    public void Un_tope_desmesurado_se_recorta_y_todos_los_tokens_emitidos_verifican()
    {
        var f = Crear(tope: 100_000);
        var centros = Enumerable.Range(1, 95).Select(i => new CentroConFechaMaxima(
            Guid.Parse($"bbbbbbbb-0000-0000-0000-{i:D12}"), new DateOnly(2026, 12, 31))).ToList();

        var tokens = f.Firmar(new CredencialParaFirmar(CredencialId, 3, centros));

        tokens.Should().HaveCount(95, "por encima de tres Centros, uno por código, diga lo que diga la configuración");
        tokens.Should().OnlyContain(t => t.Length <= 4096);
        tokens.Select(t => f.Verificar(t)).Should().OnlyContain(v => v != null);
        tokens.SelectMany(t => f.Verificar(t)!.Centros).Should().HaveCount(95);
    }

    [Fact]
    public void Una_clave_retirada_se_conserva_hasta_30_dias_despues_de_su_fecha_maxima_y_se_retira_al_dia_siguiente()
    {
        var f = Crear();
        var t0 = UnToken(f); // 2026-12-31
        f.Rotar();
        f.Rotar();

        _reloj.Ahora = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        f.Rotar();
        f.Verificar(t0).Should().NotBeNull("el 31 la credencial aún vale");

        _reloj.Ahora = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        f.Rotar();
        f.Verificar(t0).Should().NotBeNull("vencida la credencial, la clave verifica aún 30 días para la salida");

        _reloj.Ahora = new DateTimeOffset(2027, 1, 30, 12, 0, 0, TimeSpan.Zero);
        f.Rotar();
        f.Verificar(t0).Should().NotBeNull("2026-12-31 + 30 días = 2027-01-30, ese día incluido");

        _reloj.Ahora = new DateTimeOffset(2027, 1, 31, 0, 0, 0, TimeSpan.Zero);
        f.Rotar();
        f.Verificar(t0).Should().BeNull();
    }

    [Fact]
    public void Una_clave_retirada_que_nunca_firmo_no_se_conserva()
    {
        var f = Crear();
        f.Rotar(); // la primera nace aquí y nunca firma
        var kidSinFirmar = f.ClavesPublicasVigentes().Single().Kid;

        f.Rotar();

        f.ClavesPublicasVigentes().Should().ContainSingle().Which.Kid.Should().NotBe(kidSinFirmar);
        LeerClavesDelFichero().Should().ContainSingle("no hay ningún token suyo que verificar");
    }

    [Fact]
    public void Rotar_con_un_kid_dado_lo_activa_y_repetirlo_no_rota_otra_vez()
    {
        var f = Crear();
        var t0 = UnToken(f);
        var kid = f.NuevoKid();

        f.Rotar(kid);
        var claves = f.ClavesPublicasVigentes();
        f.Rotar(kid); // un reintento de la transacción del Command

        f.ClavesPublicasVigentes().Should().BeEquivalentTo(claves, "repetir la misma rotación no crea otra clave");
        f.ClavesPublicasVigentes().Single(c => c.Activa).Kid.Should().Be(kid);
        f.Verificar(t0).Should().NotBeNull();
    }

    [Fact]
    public void Rotar_con_el_kid_de_una_clave_retirada_o_con_un_kid_mal_formado_falla_sin_tocar_el_llavero()
    {
        var f = Crear();
        UnToken(f);
        var kidAnterior = f.ClavesPublicasVigentes().Single().Kid;
        f.Rotar();
        var antes = File.ReadAllText(Fichero);

        f.Invoking(x => x.Rotar(kidAnterior)).Should().Throw<RotacionDeClaveSustituidaException>()
            .Which.Kid.Should().Be(kidAnterior);
        f.Invoking(x => x.Rotar("NO-HEX")).Should().Throw<ArgumentException>();
        f.Invoking(x => x.RotarDeEmergencia("NO-HEX", new(kidAnterior))).Should().Throw<ArgumentException>();

        File.ReadAllText(Fichero).Should().Be(antes);
    }

    [Fact]
    public async Task Dos_instancias_que_confirman_la_misma_emergencia_solo_publican_una_clave()
    {
        if (Environment.GetEnvironmentVariable("TALVEG_ENSAYO_DOS_PROCESOS") is { Length: > 0 } ensayo)
        {
            await ConfirmarDesdeOtroProcesoAsync(Guid.ParseExact(ensayo, "N"));
            return;
        }

        var primera = Crear();
        var anterior = UnToken(primera);
        var segunda = Crear();
        var observada = new ClaveCarnesObservada(primera.ClavesPublicasVigentes().Single().Kid);
        segunda.ClavesPublicasVigentes().Single().Kid.Should().Be(observada.Kid);
        var inicio = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<string?> ConfirmarAsync(FirmanteCredencialAcceso instancia)
        {
            var kid = instancia.NuevoKid();
            await inicio.Task;
            try
            {
                instancia.RotarDeEmergencia(kid, observada);
                return kid;
            }
            catch (ClaveCarnesCambiadaException)
            {
                return null;
            }
        }

        var una = ConfirmarAsync(primera);
        var otra = ConfirmarAsync(segunda);
        inicio.SetResult();
        var resultados = await Task.WhenAll(una, otra);
        var publicada = resultados.OfType<string>().Should().ContainSingle().Which;
        var lector = Crear();
        lector.ClavesPublicasVigentes().Single().Kid.Should().Be(publicada);
        lector.Verificar(anterior).Should().BeNull();
    }

    // El ensayo opcional usa dos procesos de prueba y un directorio temporal exclusivo.
    // Cada uno comprueba el resultado del otro antes de terminar. Solo comparten datos ficticios.
    private async Task ConfirmarDesdeOtroProcesoAsync(Guid ensayo)
    {
        var carpeta = Path.Combine(Path.GetTempPath(), $"talveg-ensayo-{ensayo:N}");
        var puesto = Environment.GetEnvironmentVariable("TALVEG_PUESTO_ENSAYO");
        if (puesto is not ("a" or "b") || !Directory.Exists(carpeta))
            throw new InvalidOperationException("Falta el puesto o la carpeta del ensayo.");

        var otro = puesto == "a" ? "b" : "a";
        var fichero = Path.Combine(carpeta, "carnes.json");
        using var plazo = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        async Task EsperarAsync(string marca)
        {
            while (!File.Exists(Path.Combine(carpeta, marca)))
                await Task.Delay(25, plazo.Token);
        }

        // El segundo proveedor se abre cuando el primero ya ha escrito el llavero inicial.
        if (puesto == "b")
            await EsperarAsync("a-listo");
        var proteccion = DataProtectionProvider.Create(Directory.CreateDirectory(Path.Combine(carpeta, "proteccion")));
        var espera = new RelojDelEnsayo(Path.Combine(carpeta, $"{puesto}-esperando"));
        var instancia = new FirmanteCredencialAcceso(new LlaveroCredencialAcceso(fichero, proteccion, reloj: espera),
            Options.Create(new OpcionesFirmaCredencialAcceso()), _reloj);
        if (puesto == "a")
            instancia.Rotar();
        var observada = new ClaveCarnesObservada(instancia.ClavesPublicasVigentes().Single().Kid);
        var kid = instancia.NuevoKid();
        File.WriteAllText(Path.Combine(carpeta, $"{puesto}-observada"), observada.Kid);
        File.WriteAllText(Path.Combine(carpeta, $"{puesto}-listo"), "");
        await EsperarAsync($"{otro}-listo");
        File.ReadAllText(Path.Combine(carpeta, $"{otro}-observada")).Should().Be(observada.Kid);
        espera.Observar = true;
        try
        {
            instancia.RotarDeEmergencia(kid, observada);
            File.WriteAllText(Path.Combine(carpeta, $"{puesto}-publicada"), kid);
        }
        catch (ClaveCarnesCambiadaException)
        {
            File.WriteAllText(Path.Combine(carpeta, $"{puesto}-rechazada"), "");
        }
        File.WriteAllText(Path.Combine(carpeta, $"{puesto}-fin"), "");
        await EsperarAsync($"{otro}-fin");
        var publicada = Directory.GetFiles(carpeta, "*-publicada").Single();
        Directory.GetFiles(carpeta, "*-rechazada").Should().ContainSingle();
        Crear(fichero, proteccion).ClavesPublicasVigentes().Single().Kid.Should().Be(File.ReadAllText(publicada));
    }

    private sealed class RelojDelEnsayo(string marca) : TimeProvider
    {
        private int _lecturas;
        public bool Observar { get; set; }

        public override long GetTimestamp()
        {
            // TomarCandado lee el inicio y vuelve a medir al encontrar el fichero ocupado.
            if (Observar && ++_lecturas == 2)
                File.WriteAllText(marca, "");
            return base.GetTimestamp();
        }
    }

    [Fact]
    public void La_emergencia_con_un_kid_dado_deja_solo_esa_clave_y_repetirla_no_la_cambia()
    {
        var f = Crear();
        var t0 = UnToken(f);
        var kid = f.NuevoKid();

        var observada = new ClaveCarnesObservada(f.ClavesPublicasVigentes().Single().Kid);
        f.RotarDeEmergencia(kid, observada);
        var spki = f.ClavesPublicasVigentes().Single().SpkiBase64;
        f.RotarDeEmergencia(kid, observada);

        f.ClavesPublicasVigentes().Should().ContainSingle().Which.Should().Be(new ClavePublicaCredencial(kid, spki, true));
        f.Verificar(t0).Should().BeNull("la emergencia retira la clave de t0 al momento, sin los 30 días");
    }

    [Fact]
    public void Repetir_una_emergencia_ya_relevada_por_otra_rotacion_falla_sin_vaciar_el_llavero()
    {
        var f = Crear();
        var kid = f.NuevoKid();
        f.RotarDeEmergencia(kid, new(Kid: null));
        UnToken(f); // la clave de la emergencia firma, así sigue verificando tras retirarse
        f.Rotar(); // otra rotación posterior la releva
        var antes = File.ReadAllText(Fichero);

        f.Invoking(x => x.RotarDeEmergencia(kid, new(Kid: null))).Should().Throw<RotacionDeClaveSustituidaException>()
            .Which.Kid.Should().Be(kid);

        File.ReadAllText(Fichero).Should().Be(antes, "el reintento no deshace la rotación posterior");
    }

    [Fact]
    public void Una_emergencia_relevada_por_otra_no_borra_la_nueva_aunque_ya_no_quede_su_kid()
    {
        var primero = Crear();
        var segundo = Crear();
        var inicial = new ClaveCarnesObservada(Kid: null);
        var kid = primero.NuevoKid();
        primero.RotarDeEmergencia(kid, inicial);
        segundo.RotarDeEmergencia(segundo.NuevoKid(), new(kid));
        var renovado = UnToken(segundo);
        var antes = File.ReadAllBytes(Fichero);

        primero.Invoking(f => f.RotarDeEmergencia(kid, inicial)).Should().Throw<ClaveCarnesCambiadaException>();
        File.ReadAllBytes(Fichero).Should().Equal(antes);
        Crear().Verificar(renovado).Should().NotBeNull();
    }

    [Fact]
    public void Dos_versiones_ilegibles_para_una_instancia_no_son_la_misma_confirmacion()
    {
        var firmante = Crear();
        UnToken(firmante);
        var sinProteccionOriginal = new LlaveroCredencialAcceso(Fichero, new EphemeralDataProtectionProvider());
        var observada = sinProteccionOriginal.ConsultarActiva().Activa;
        observada.Ilegible.Should().BeTrue();
        firmante.RotarDeEmergencia(firmante.NuevoKid(), new(firmante.ClavesPublicasVigentes().Single().Kid));
        var renovado = UnToken(firmante);
        var antes = File.ReadAllBytes(Fichero);

        sinProteccionOriginal.Invoking(l => l.RotarDeEmergencia(firmante.NuevoKid(), observada))
            .Should().Throw<ClaveCarnesCambiadaException>();
        File.ReadAllBytes(Fichero).Should().Equal(antes);
        Crear().Verificar(renovado).Should().NotBeNull();
    }

    [Fact]
    public void Dos_ficheros_ilegibles_con_el_mismo_texto_decodificado_exigen_confirmaciones_distintas()
    {
        Directory.CreateDirectory(_directorio);
        var llavero = new LlaveroCredencialAcceso(Fichero, _proteccion);
        byte[] primera = [0x80];
        File.WriteAllBytes(Fichero, primera);
        var texto = File.ReadAllText(Fichero);
        var observada = llavero.ConsultarActiva().Activa;
        observada.Ilegible.Should().BeTrue();

        byte[] segunda = [0x81];
        File.WriteAllBytes(Fichero, segunda);
        File.ReadAllText(Fichero).Should().Be(texto);
        llavero.Invoking(l => l.RotarDeEmergencia(LlaveroCredencialAcceso.NuevoKid(), observada))
            .Should().Throw<ClaveCarnesCambiadaException>();
        File.ReadAllBytes(Fichero).Should().Equal(segunda);
    }

    [Fact]
    public void La_emergencia_puede_sustituir_el_mismo_llavero_ilegible_que_se_confirmo()
    {
        var llavero = new LlaveroCredencialAcceso(Fichero, _proteccion);
        UnToken(Crear());
        File.WriteAllText(Fichero, "{");
        var observada = llavero.ConsultarActiva().Activa;
        observada.Ilegible.Should().BeTrue();

        var kid = LlaveroCredencialAcceso.NuevoKid();
        llavero.RotarDeEmergencia(kid, observada);
        Crear().ClavesPublicasVigentes().Single().Kid.Should().Be(kid);
    }

    [Fact]
    public void Instancias_en_paralelo_sobre_el_mismo_fichero_no_pierden_la_primera_clave()
    {
        // Cada instancia hace de proceso distinto (caché propia); el cerrojo de fichero y la relectura impiden que dos
        // «primeras emisiones» creen dos claves y la segunda pise a la primera.
        var tokens = Enumerable.Range(0, 8).AsParallel().WithDegreeOfParallelism(8)
            .Select(_ => { var f = Crear(); return (f, token: UnToken(f)); }).ToList();

        var uno = Crear();
        tokens.Select(x => uno.Verificar(x.token)).Should().OnlyContain(v => v != null, "todos firmaron con la misma clave persistida");
        uno.ClavesPublicasVigentes().Should().ContainSingle();
    }

    private IReadOnlyList<System.Text.Json.JsonElement> LeerClavesDelFichero() =>
        System.Text.Json.JsonDocument.Parse(File.ReadAllText(Fichero)).RootElement.GetProperty("Claves")
            .EnumerateArray().Select(e => e.Clone()).ToList();

    [Fact]
    public void La_rotacion_de_emergencia_invalida_todo_lo_emitido()
    {
        var f = Crear();
        var t0 = UnToken(f);
        f.Rotar();
        var t1 = UnToken(f);

        f.RotarDeEmergencia(f.NuevoKid(), new(f.ClavesPublicasVigentes().Single(c => c.Activa).Kid));

        f.ClavesPublicasVigentes().Should().ContainSingle();
        f.Verificar(t0).Should().BeNull();
        f.Verificar(t1).Should().BeNull();
        f.Verificar(UnToken(f)).Should().NotBeNull("lo emitido después sí vale");
    }

    [Fact]
    public void La_emergencia_corta_tambien_la_salida_que_la_conservacion_de_30_dias_mantenia()
    {
        // O0-3b convive con O0-2: la salida sobre una entrada abierta exige que el token siga verificando, y la emergencia
        // retira al momento también la clave que la rotación ordinaria conservaba 30 días solo para las salidas.
        var f = Crear();
        var t0 = UnToken(f); // fecha máxima 2026-12-31
        f.Rotar();
        _reloj.Ahora = new DateTimeOffset(2027, 1, 15, 12, 0, 0, TimeSpan.Zero);
        var caducado = f.Verificar(t0);
        caducado.Should().NotBeNull("dentro de los 30 días la clave retirada sigue verificando para la salida");
        caducado!.Cubre(Centro1).Should().BeTrue();

        f.RotarDeEmergencia(f.NuevoKid(), new(f.ClavesPublicasVigentes().Single(c => c.Activa).Kid));

        f.Verificar(t0).Should().BeNull("la emergencia no conserva nada, tampoco para la salida");
    }

    [Fact]
    public void El_llavero_persiste_y_otra_instancia_verifica_lo_firmado()
    {
        var token = UnToken(Crear());
        Crear().Verificar(token).Should().NotBeNull();
    }

    [Fact]
    public void La_privada_va_protegida_y_sin_el_protector_ni_se_firma_ni_se_verifica()
    {
        var token = UnToken(Crear());

        var f = Crear(proteccion: new EphemeralDataProtectionProvider());

        f.Verificar(token).Should().BeNull("sin Data Protection no se puede comprobar la integridad del llavero");
        f.Invoking(x => x.Firmar(Credencial())).Should().Throw<InvalidOperationException>();

        // Lo guardado no es un PKCS#8 importable: va protegido.
        foreach (var clave in LeerClavesDelFichero())
        {
            var guardada = clave.GetProperty("PrivadaProtegida").GetString()!;
            using var ecdsa = ECDsa.Create();
            var bytes = Encoding.UTF8.GetBytes(guardada);
            ecdsa.Invoking(e => e.ImportPkcs8PrivateKey(bytes, out _)).Should().Throw<CryptographicException>();
        }
    }

    [Fact]
    public void Un_json_manipulado_con_una_publica_ajena_se_rechaza()
    {
        var f = Crear();
        UnToken(f);

        // El atacante genera su par, sustituye la pública del llavero y firma un token con su privada y el kid vigente.
        using var suya = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var kid = f.ClavesPublicasVigentes().Single().Kid;
        var actual = File.ReadAllText(Fichero);
        var spkiOriginal = f.ClavesPublicasVigentes().Single().SpkiBase64;
        File.WriteAllText(Fichero, actual.Replace(spkiOriginal, Convert.ToBase64String(suya.ExportSubjectPublicKeyInfo())));

        var cuerpo = FormatoTokenCredencial.Cuerpo(kid, CredencialId, 3, [new(Centro1, new DateOnly(2026, 12, 31))]);
        var firma = FormatoTokenCredencial.NormalizarSBaja(suya.SignData(
            Encoding.UTF8.GetBytes(cuerpo), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        var falso = FormatoTokenCredencial.Componer(cuerpo, firma);

        Crear().Verificar(falso).Should().BeNull();
    }

    [Fact]
    public void Un_llavero_ilegible_falla_cerrado_y_no_se_regenera()
    {
        Directory.CreateDirectory(_directorio);
        File.WriteAllText(Fichero, "{ esto no es json");
        var f = Crear();

        f.Verificar("v1.0123456789abcdef.1111111a22223333444455555555555b.3.aaaaaaaa000000000000000000000001:20261231." +
                    new string('A', 86)).Should().BeNull();
        f.Invoking(x => x.Firmar(Credencial())).Should().Throw<InvalidOperationException>();
        File.ReadAllText(Fichero).Should().Be("{ esto no es json", "no se sustituye en silencio");
    }
}
