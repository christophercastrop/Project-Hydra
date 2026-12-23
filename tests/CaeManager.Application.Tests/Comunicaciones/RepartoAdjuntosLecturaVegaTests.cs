using CaeManager.Application.Comunicaciones.LecturaVega;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRepartoAdjuntos;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Plataforma;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// El estado que el reparto deriva de la lectura que Vega guardó de un adjunto de entrada (DN-K, D1 a D3, 2026-11-22): sin lectura o
/// con la lectura fallida no hay estado; «No CAE» y «CAE» exigen confianza de 70 o más (y «CAE», un dueño único); lo demás es dudoso y
/// no propone tipo ni dueño. El umbral es el de la lectura (<see cref="LectorVegaAdjunto.UmbralConfianzaSugerencia"/>): una sola constante.
/// </summary>
public class RepartoAdjuntosLecturaVegaTests
{
    private static readonly DateTime Ahora = new(2026, 11, 23, 10, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Trabajador = Guid.NewGuid();
    private static readonly Guid Empresa = Guid.NewGuid();
    private static readonly Guid Tipo = Guid.NewGuid();

    private static LecturaVegaAdjunto Leida(bool? esCae, int confianza, Guid? trabajador = null, Guid? empresa = null) =>
        LecturaVegaAdjunto.Leida(Guid.NewGuid(), esCae, "Aptitud médica", Tipo, confianza, trabajador, empresa, "modelo", Ahora);

    [Fact]
    public void El_umbral_es_el_de_la_lectura_de_Vega_y_vale_70()
    {
        LectorVegaAdjunto.UmbralConfianzaSugerencia.Should().Be(70);
    }

    [Fact]
    public void Sin_lectura_o_con_la_lectura_fallida_no_hay_estado()
    {
        DerivacionLecturaVega.Derivar(null).Should().BeNull();
        DerivacionLecturaVega.Derivar(LecturaVegaAdjunto.Fallida(Guid.NewGuid(), "vega_error", Ahora)).Should().BeNull();
    }

    [Theory]
    [InlineData(70, EstadoLecturaVega.NoCae)]
    [InlineData(100, EstadoLecturaVega.NoCae)]
    [InlineData(69, EstadoLecturaVega.Dudoso)]
    [InlineData(0, EstadoLecturaVega.Dudoso)]
    public void No_CAE_exige_confianza_de_70_o_mas(int confianza, EstadoLecturaVega esperado)
    {
        DerivacionLecturaVega.Derivar(Leida(esCae: false, confianza))!.Estado.Should().Be(esperado);
    }

    [Theory]
    [InlineData(70, EstadoLecturaVega.Cae)]
    [InlineData(69, EstadoLecturaVega.Dudoso)]
    public void CAE_con_dueno_unico_exige_confianza_de_70_o_mas(int confianza, EstadoLecturaVega esperado)
    {
        DerivacionLecturaVega.Derivar(Leida(esCae: true, confianza, trabajador: Trabajador))!.Estado.Should().Be(esperado);
    }

    [Fact]
    public void CAE_con_dueno_unico_propone_tipo_y_dueno_Trabajador_o_Empresa()
    {
        var deTrabajador = DerivacionLecturaVega.Derivar(Leida(true, 90, trabajador: Trabajador))!;
        var deEmpresa = DerivacionLecturaVega.Derivar(Leida(true, 90, empresa: Empresa))!;

        deTrabajador.Should().Be(new LecturaVegaRepartoDto(EstadoLecturaVega.Cae, "Aptitud médica", Tipo, Trabajador, null));
        deEmpresa.Should().Be(new LecturaVegaRepartoDto(EstadoLecturaVega.Cae, "Aptitud médica", Tipo, null, Empresa));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void Sin_dueno_unico_o_sin_pronunciarse_es_dudoso_aunque_la_confianza_sea_alta(bool? esCae)
    {
        DerivacionLecturaVega.Derivar(Leida(esCae, 95)).Should().Be(new LecturaVegaRepartoDto(EstadoLecturaVega.Dudoso, null, null, null, null));
    }

    [Fact]
    public void El_dudoso_no_propone_tipo_ni_dueno_aunque_la_lectura_guardada_los_tenga()
    {
        var dudoso = DerivacionLecturaVega.Derivar(Leida(esCae: true, confianza: 40, trabajador: Trabajador))!;

        dudoso.Estado.Should().Be(EstadoLecturaVega.Dudoso);
        dudoso.TipoDetectado.Should().BeNull();
        dudoso.TipoDocumentoPropuestoId.Should().BeNull();
        dudoso.DuenoTrabajadorId.Should().BeNull();
        dudoso.DuenoEmpresaId.Should().BeNull();
    }

    // ---------- La consulta ----------

    private readonly ComunicacionesQueryContextFalso _contexto = new();
    private readonly Guid _empresaConversacionId = Guid.NewGuid();
    private readonly Conversacion _conversacion;

    public RepartoAdjuntosLecturaVegaTests() => _conversacion = new Conversacion("Documentación", empresaId: _empresaConversacionId);

    private AdjuntoMensaje Sembrar()
    {
        if (!_contexto.ListaConversaciones.Contains(_conversacion)) _contexto.ListaConversaciones.Add(_conversacion);
        var mensaje = new Mensaje(_conversacion.Id, DireccionMensaje.Entrante, CanalConversacion.Correo, "remitente", "asunto", DateTime.UtcNow);
        var adjunto = new AdjuntoMensaje(mensaje.Id, "aptitud.pdf", "application/pdf", 2, "clave");
        _contexto.ListaMensajes.Add(mensaje);
        _contexto.ListaAdjuntosMensaje.Add(adjunto);
        return adjunto;
    }

    private Task<IReadOnlyList<AdjuntoRepartoDto>> Leer(AlcanceDatosServiceFalso? alcance = null, bool sesionPrivilegiada = false) =>
        new ObtenerRepartoAdjuntosQueryHandler(
            _contexto, alcance ?? new AlcanceDatosServiceFalso(), new PoliticaNotaInternaFalsa(true), new DocumentosQueryContextFalso(),
            new ProyectosQueryContextFalso(), new SesionFalsa(sesionPrivilegiada), Common.LecturaConVisibilidadPruebas.Sobre(_contexto))
            .Handle(new ObtenerRepartoAdjuntosQuery(_conversacion.Id), CancellationToken.None);

    [Fact]
    public async Task Sin_lectura_guardada_la_fila_sale_sin_estado_de_Vega()
    {
        Sembrar();

        (await Leer()).Single().LecturaVega.Should().BeNull();
    }

    [Fact]
    public async Task Cada_adjunto_sale_con_su_propia_lectura_y_la_fallida_no_cuenta()
    {
        var noCae = Sembrar();
        var fallida = Sembrar();
        var sinLectura = Sembrar();
        _contexto.ListaLecturasVegaAdjunto.Add(LecturaVegaAdjunto.Leida(noCae.Id, false, "Factura", null, 80, null, null, null, Ahora));
        _contexto.ListaLecturasVegaAdjunto.Add(LecturaVegaAdjunto.Fallida(fallida.Id, "vega_error", Ahora));

        var filas = await Leer();

        filas.Single(f => f.Id == noCae.Id).LecturaVega!.Estado.Should().Be(EstadoLecturaVega.NoCae);
        filas.Single(f => f.Id == fallida.Id).LecturaVega.Should().BeNull();
        filas.Single(f => f.Id == sinLectura.Id).LecturaVega.Should().BeNull();
    }

    [Fact]
    public async Task El_dueno_Trabajador_que_la_sesion_no_alcanza_no_sale_y_la_fila_queda_dudosa_sin_propuesta()
    {
        var adjunto = Sembrar();
        _contexto.ListaLecturasVegaAdjunto.Add(LecturaVegaAdjunto.Leida(adjunto.Id, true, "Aptitud médica", Tipo, 90, Trabajador, null, null, Ahora));

        var sinTrabajadores = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [], empresaIdsVisibles: [_empresaConversacionId], empresaIdsParaGestion: [_empresaConversacionId]);

        (await Leer(sinTrabajadores)).Single().LecturaVega.Should().Be(new LecturaVegaRepartoDto(EstadoLecturaVega.Dudoso, null, null, null, null));
        (await Leer()).Single().LecturaVega!.Should().Be(new LecturaVegaRepartoDto(EstadoLecturaVega.Cae, "Aptitud médica", Tipo, Trabajador, null));
    }

    [Fact]
    public async Task El_dueno_Empresa_que_la_sesion_no_alcanza_para_gestion_no_sale_y_la_fila_queda_dudosa_sin_propuesta()
    {
        var adjunto = Sembrar();
        _contexto.ListaLecturasVegaAdjunto.Add(LecturaVegaAdjunto.Leida(adjunto.Id, true, "Seguro", Tipo, 90, null, Empresa, null, Ahora));

        var sinEmpresa = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [], empresaIdsVisibles: [_empresaConversacionId, Empresa], empresaIdsParaGestion: [_empresaConversacionId]);

        (await Leer(sinEmpresa)).Single().LecturaVega.Should().Be(new LecturaVegaRepartoDto(EstadoLecturaVega.Dudoso, null, null, null, null));
        (await Leer()).Single().LecturaVega!.DuenoEmpresaId.Should().Be(Empresa);
    }

    // El dominio no deja guardar los dos dueños, pero la tabla no lo impide (no hay CHECK): la fila se escribe por reflexión, como
    // llegaría de una escritura que no pasara por el dominio.
    private static LecturaVegaAdjunto LeidaConLosDosDuenos(Guid adjuntoId)
    {
        var lectura = LecturaVegaAdjunto.Leida(adjuntoId, true, "Aptitud médica", Tipo, 90, Trabajador, null, null, Ahora);
        typeof(LecturaVegaAdjunto).GetProperty(nameof(LecturaVegaAdjunto.DuenoEmpresaId))!.SetValue(lectura, Empresa);
        return lectura;
    }

    // Con los dos dueños la regla de los dos dueños decide antes que la cartera, así que este caso no prueba la comprobación de cartera
    // (la prueban los dos tests de un único dueño de arriba): prueba que el dueño que la sesión sí alcanza tampoco se propone.
    [Fact]
    public async Task Con_los_dos_duenos_y_la_sesion_alcanzando_solo_a_uno_la_fila_es_dudosa_y_no_propone_al_que_alcanza()
    {
        var adjunto = Sembrar();
        _contexto.ListaLecturasVegaAdjunto.Add(LeidaConLosDosDuenos(adjunto.Id));

        // Alcanza la Empresa y no el Trabajador: nunca un «CAE» que proponga a la Empresa por el documento de un Trabajador que no ve.
        var sinTrabajadores = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [], empresaIdsVisibles: [_empresaConversacionId, Empresa], empresaIdsParaGestion: [_empresaConversacionId, Empresa]);
        // Y al revés.
        var sinEmpresa = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [Trabajador], empresaIdsVisibles: [_empresaConversacionId], empresaIdsParaGestion: [_empresaConversacionId]);

        var dudoso = new LecturaVegaRepartoDto(EstadoLecturaVega.Dudoso, null, null, null, null);
        (await Leer(sinTrabajadores)).Single().LecturaVega.Should().Be(dudoso);
        (await Leer(sinEmpresa)).Single().LecturaVega.Should().Be(dudoso);
    }

    [Fact]
    public async Task Un_CAE_sin_ningun_dueno_sale_de_la_consulta_como_dudoso_sin_tipo_ni_dueno()
    {
        var adjunto = Sembrar();
        _contexto.ListaLecturasVegaAdjunto.Add(LecturaVegaAdjunto.Leida(adjunto.Id, true, "Aptitud médica", Tipo, 95, null, null, null, Ahora));

        (await Leer()).Single().LecturaVega.Should().Be(new LecturaVegaRepartoDto(EstadoLecturaVega.Dudoso, null, null, null, null));
    }

    // La derivación ya no da un «CAE» sin dueño (exige TieneDuenoUnico), así que la consulta de arriba no llega a la defensa de la salida:
    // esta la prueba sola, por si la derivación cambiara. Lo que no es «CAE» no se toca: «No CAE» y el dudoso no llevan dueño.
    [Fact]
    public async Task La_salida_de_la_consulta_degrada_por_si_misma_un_CAE_sin_ningun_dueno()
    {
        static Task<bool> Visible(Guid _) => Task.FromResult(true);
        var dudoso = new LecturaVegaRepartoDto(EstadoLecturaVega.Dudoso, null, null, null, null);
        var noCae = new LecturaVegaRepartoDto(EstadoLecturaVega.NoCae, null, null, null, null);

        (await ObtenerRepartoAdjuntosQueryHandler.LecturaAlcanzableAsync(
            new LecturaVegaRepartoDto(EstadoLecturaVega.Cae, "Aptitud médica", Tipo, null, null), Visible, Visible)).Should().Be(dudoso);
        (await ObtenerRepartoAdjuntosQueryHandler.LecturaAlcanzableAsync(noCae, Visible, Visible)).Should().Be(noCae);
        (await ObtenerRepartoAdjuntosQueryHandler.LecturaAlcanzableAsync(dudoso, Visible, Visible)).Should().Be(dudoso);
    }

    [Fact]
    public async Task Con_los_dos_duenos_no_hay_dueno_unico_y_la_fila_es_dudosa_aunque_la_sesion_alcance_a_los_dos()
    {
        var adjunto = Sembrar();
        _contexto.ListaLecturasVegaAdjunto.Add(LeidaConLosDosDuenos(adjunto.Id));

        (await Leer()).Single().LecturaVega.Should().Be(new LecturaVegaRepartoDto(EstadoLecturaVega.Dudoso, null, null, null, null));
    }

    [Fact]
    public async Task Cada_lista_de_alcance_se_pide_una_sola_vez_por_consulta_para_todos_los_duenos_y_destinos()
    {
        var adjuntos = Enumerable.Range(0, 6).Select(_ => Sembrar()).ToList();
        // Lo que pide la consulta sin lecturas ni destinos (la visibilidad del hilo), para contar solo lo que añaden las filas.
        var sinLecturas = new AlcanceQueCuenta();
        await Leer(sinLecturas);
        // Un Trabajador o una Empresa distintos por fila, y cada adjunto con su dueño también como destino.
        for (var i = 0; i < adjuntos.Count; i++)
        {
            Guid? trabajador = i % 2 == 0 ? Guid.NewGuid() : null;
            Guid? empresa = i % 2 == 0 ? null : Guid.NewGuid();
            adjuntos[i].FijarDestino(trabajador, empresa, null);
            _contexto.ListaLecturasVegaAdjunto.Add(LecturaVegaAdjunto.Leida(adjuntos[i].Id, true, "Seguro", Tipo, 90, trabajador, empresa, null, Ahora));
        }
        var alcance = new AlcanceQueCuenta();

        var filas = await Leer(alcance);

        filas.Should().HaveCount(6).And.OnlyContain(f => f.LecturaVega!.Estado == EstadoLecturaVega.Cae)
            .And.OnlyContain(f => f.DestinoTrabajadorId != null || f.DestinoEmpresaId != null);
        (alcance.LecturasTrabajadores - sinLecturas.LecturasTrabajadores).Should().Be(1);
        (alcance.LecturasEmpresasParaGestion - sinLecturas.LecturasEmpresasParaGestion).Should().Be(1);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task CarteraEnMemoria_decide_la_Empresa_para_gestion_igual_que_la_extension(bool accesoTotal, bool enLaCartera)
    {
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: accesoTotal, empresaIdsParaGestion: accesoTotal ? null : enLaCartera ? [Empresa] : []);

        foreach (var comoConjunto in new[] { true, false })
            (await new CaeManager.Application.Common.CarteraEnMemoria(alcance, comoConjunto).EmpresaParaGestionVisibleAsync(Empresa))
                .Should().Be(await CaeManager.Application.Common.AlcanceDatosServiceExtensions.EmpresaParaGestionVisibleAsync(alcance, Empresa))
                .And.Be(accesoTotal || enLaCartera);
    }

    // Vuelve a implementar la interfaz para contar cuántas veces se pide cada lista de alcance; lo demás, como el falso de siempre.
    private sealed class AlcanceQueCuenta : AlcanceDatosServiceFalso, CaeManager.Application.Common.IAlcanceDatosService
    {
        public int LecturasTrabajadores { get; private set; }
        public int LecturasEmpresasParaGestion { get; private set; }

        public new Task<IReadOnlyList<Guid>?> ObtenerTrabajadorIdsVisiblesAsync(CancellationToken cancellationToken = default)
        {
            LecturasTrabajadores++;
            return base.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        }

        public new Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsParaGestionAsync(CancellationToken cancellationToken = default)
        {
            LecturasEmpresasParaGestion++;
            return base.ObtenerEmpresaIdsParaGestionAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task Soporte_TALVEG_en_Sesion_Privilegiada_recibe_el_reparto_sin_leer_la_tabla_de_lecturas()
    {
        var adjunto = Sembrar();
        _contexto.ListaLecturasVegaAdjunto.Add(LecturaVegaAdjunto.Leida(adjunto.Id, false, "Factura", null, 80, null, null, null, Ahora));

        var filas = await Leer(sesionPrivilegiada: true);

        // Con la lectura guardada y sin leerla: cae_app_soporte no tiene concesión sobre la tabla y leerla daría un 42501.
        filas.Single().LecturaVega.Should().BeNull();
        (await Leer()).Single().LecturaVega!.Estado.Should().Be(EstadoLecturaVega.NoCae);
    }

    private sealed class SesionFalsa(bool activa) : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) => RevalidarAsync(cancellationToken);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) => Task.FromResult<SesionPrivilegiadaActiva?>(
            activa ? new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), CapacidadPrivilegio.SoporteLectura, null) : null);
    }
}
