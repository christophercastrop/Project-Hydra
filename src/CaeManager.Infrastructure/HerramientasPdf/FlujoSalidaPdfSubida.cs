namespace CaeManager.Infrastructure.HerramientasPdf;

/// <summary>
/// Cuenta desde el inicio del PDF para que las posiciones de la tabla de referencias excluyan las
/// confirmaciones. PDFsharp 6.2.4 consulta Position y vacía el flujo al guardar. Solo el formato
/// Verbose vuelve a escribir la cabecera y requiere desplazamiento.
/// </summary>
internal sealed class FlujoSalidaPdfSubida(Stream salida, int cota) : Stream
{
    private long _escritos;

    public bool CotaSuperada { get; private set; }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _escritos;
    public override long Position
    {
        get => _escritos;
        set => throw new NotSupportedException();
    }

    public override void Flush() => salida.Flush();

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void WriteByte(byte value) => Write([value]);

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (CotaSuperada || buffer.Length > cota - _escritos)
        {
            CotaSuperada = true;
            throw new InvalidDataException("El PDF combinado supera el tamaño máximo admitido.");
        }

        salida.Write(buffer);
        _escritos += buffer.Length;
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
