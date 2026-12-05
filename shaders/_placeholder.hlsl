// Stand-in for passes that don't have a real shader yet: draws nothing.
// The vertex shader collapses every vertex to a point outside the clip volume.
float4 VSMain(float4 position : POSITION0) : POSITION0
{
    return float4(0, 0, 2, 1) + position * 0;
}

float4 PSMain() : COLOR0
{
    return float4(1, 0, 1, 1); // magenta, in case something does get through
}
