#version 430
layout(local_size_x = 64) in;

uniform int buffer_size;
uniform float fixed_point_scale;

layout(std140, binding = 1) buffer staging_histogram_buffer
{
	uvec4 histogram_staging[];
};

layout(std140, binding = 2) buffer histogram_buffer
{
	vec4 histogram[];
};

//Flush accumulation from int buffer into float buffer
void main()
{
	uint gid = gl_GlobalInvocationID.x;
	if (gid >= uint(buffer_size))
		return;

	uvec4 q = histogram_staging[gid];
	if (q == uvec4(0))
		return;

	histogram[gid] += vec4(q) / fixed_point_scale;
	histogram_staging[gid] = uvec4(0);
}
