// Copyright (c) VolcanicArts. Licensed under the GPL-3.0 License.
// See the LICENSE file in the repository root for full license text.

using System.Numerics;

namespace VRCOSC.App.Nodes.Types.Math;

[Node("Deadzone", "Math")]
public class DeadzoneNode<T> : ValueComputeNode<T> where T : INumber<T>
{
    [InputMode(InputModes.Connection)]
    public ValueInput<T> Value = new();

    public ValueInput<T> Negative = new();
    public ValueInput<T> Positive = new();

    protected override T ComputeValue(IPulseContext c)
    {
        var value = Value.Read(c);
        var negative = Negative.Read(c);
        var positive = Positive.Read(c);
        return negative < value && value < positive ? T.Zero : value;
    }
}
