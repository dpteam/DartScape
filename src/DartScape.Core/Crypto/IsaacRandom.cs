using System;

namespace DartScape.Core.Crypto
{
    /// <summary>
    /// ISAAC (Indirection, Shift, Accumulate, Add and Count) CSPRNG.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The 317 protocol obfuscates the packet opcode stream with ISAAC seeded from a
    /// 32-bit-int array exchanged during login. Both ends must produce identical
    /// keystreams, so this is a bit-exact port of the reference generator in
    /// <c>refs\Rs317.Library.Client\isaac\ISAACRandomGenerator.cs</c> — do not "improve" it.
    /// </para>
    /// <para>
    /// It is not used here as a security primitive (it isn't one, by modern standards);
    /// it is a wire format detail.
    /// </para>
    /// </remarks>
    public sealed class IsaacRandom
    {
        private const int Size = 256;
        private const int Mask = Size - 1;
        private const int MixedMask = (Size - 1) << 2;

        private readonly int[] _results = new int[Size];
        private readonly int[] _memory = new int[Size];
        private int _accumulator;
        private int _lastResult;
        private int _counter;
        private int _count;

        /// <summary>Creates a generator seeded from <paramref name="seed"/>.</summary>
        public IsaacRandom(int[] seed)
        {
            if (seed == null) throw new ArgumentNullException("seed");
            if (seed.Length > Size)
            {
                throw new ArgumentException("Seed may not contain more than 256 ints.", "seed");
            }

            // The reference copies the seed into the start of results[] (rest stays zero) and
            // then initialises with a..h = the golden ratio. The old code started a..h at zero
            // and repeated GoldenRatio per word, which made the first mixing round a no-op.
            for (int i = 0; i < seed.Length; i++) _results[i] = seed[i];

            Initialise();
        }

        /// <summary>Reference <c>initialise()</c>: two mixing passes over the seed and state.</summary>
        private void Initialise()
        {
            unchecked
            {
                int a, b, c, d, e, f, g, h;
                a = b = c = d = e = f = g = h = (int)0x9E3779B9;

                for (int i = 0; i < 4; i++)
                {
                    Mix(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
                }

                for (int i = 0; i < Size; i += 8)
                {
                    a += _results[i];     b += _results[i + 1];
                    c += _results[i + 2]; d += _results[i + 3];
                    e += _results[i + 4]; f += _results[i + 5];
                    g += _results[i + 6]; h += _results[i + 7];

                    Mix(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);

                    _memory[i] = a;     _memory[i + 1] = b;
                    _memory[i + 2] = c; _memory[i + 3] = d;
                    _memory[i + 4] = e; _memory[i + 5] = f;
                    _memory[i + 6] = g; _memory[i + 7] = h;
                }

                for (int i = 0; i < Size; i += 8)
                {
                    a += _memory[i];     b += _memory[i + 1];
                    c += _memory[i + 2]; d += _memory[i + 3];
                    e += _memory[i + 4]; f += _memory[i + 5];
                    g += _memory[i + 6]; h += _memory[i + 7];

                    Mix(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);

                    _memory[i] = a;     _memory[i + 1] = b;
                    _memory[i + 2] = c; _memory[i + 3] = d;
                    _memory[i + 4] = e; _memory[i + 5] = f;
                    _memory[i + 6] = g; _memory[i + 7] = h;
                }
            }

            Isacc();
            _count = Size;
        }

        private static void Mix(ref int a, ref int b, ref int c, ref int d,
            ref int e, ref int f, ref int g, ref int h)
        {
            unchecked
            {
                a ^= b << 11; d += a; b += c;
                b ^= (int)((uint)c >> 2); e += b; c += d;
                c ^= d << 8; f += c; d += e;
                d ^= (int)((uint)e >> 16); g += d; e += f;
                e ^= f << 10; h += e; f += g;
                f ^= (int)((uint)g >> 4); a += f; g += h;
                g ^= h << 8; b += g; h += a;
                h ^= (int)((uint)a >> 9); c += h; a += b;
            }
        }

        /// <summary>Returns the next 32-bit value from the keystream.</summary>
        public int NextInt()
        {
            if (_count-- == 0)
            {
                Isacc();
                _count = Size - 1;
            }
            return _results[_count];
        }

        /// <summary>
        /// The low byte of the next keystream value, which is what the protocol XORs with
        /// the packet opcode: <c>var opcode = (wireByte ^ isaac.NextInt()) &amp; 0xFF;</c>.
        /// </summary>
        public int NextIntLowByte()
        {
            return NextInt() & 0xFF;
        }

        /// <summary>Reference <c>isaac()</c>: the unrolled two-half state mix.</summary>
        private void Isacc()
        {
            unchecked
            {
                _lastResult += ++_counter;

                for (int i = 0; i < Size; i++)
                {
                    int x = _memory[i];

                    switch (i & 3)
                    {
                        case 0: _accumulator ^= _accumulator << 13; break;
                        case 1: _accumulator ^= (int)((uint)_accumulator >> 6); break;
                        case 2: _accumulator ^= _accumulator << 2; break;
                        case 3: _accumulator ^= (int)((uint)_accumulator >> 16); break;
                    }

                    _accumulator += _memory[(i + Size / 2) & Mask];
                    int y = _memory[(x & MixedMask) >> 2] + _accumulator + _lastResult;
                    _memory[i] = y;
                    _lastResult = _memory[((y >> 8) & MixedMask) >> 2] + x;
                    _results[i] = _lastResult;
                }
            }
        }

        /// <summary>
        /// Builds the 4-int seed the 317 login block carries, derived from the
        /// client's random session seed. Kept here so client and server cannot drift.
        /// </summary>
        public static int[] BuildSeed(long sessionSeed)
        {
            unchecked
            {
                var seed = new int[4];
                seed[0] = (int)(sessionSeed >> 32);
                seed[1] = (int)sessionSeed + 1;
                seed[2] = (int)(sessionSeed >> 32) + 2;
                seed[3] = (int)sessionSeed + 3;
                return seed;
            }
        }
    }
}
