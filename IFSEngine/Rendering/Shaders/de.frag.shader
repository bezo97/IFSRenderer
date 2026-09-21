#version 430

layout(location = 0) out vec4 color;
layout(location = 1) out float de_radius_out;//kernel radius after 1st pass of the separable kernel, used in 2nd pass.

uniform int width;
uniform int height;
uniform int de_pass = 0;//0: horizontal, 1: vertical
uniform int de_kernel = 0;//0 gaussian, 1 epanechnikov, 2 triangle, 3 box
uniform float de_max_radius = 9.0;
uniform float de_min_radius = 0.0;
uniform float de_power = 0.4;
uniform float brightness = 1.0;
uniform uint max_density = 1;
uniform float fixed_point_scale = 256.0;
//results from horizontal pass
uniform sampler2D pass_0_output_color;
uniform sampler2D pass_0_output_radius;

layout(std140, binding = 1) buffer staging_histogram_buffer
{
	uvec4 histogram_staging[];
};

layout(std140, binding = 2) buffer histogram_buffer
{
	vec4 histogram[];
};

float log10(float x)
{
	return 0.30102999565 * log(x);
}

vec4 logscale(vec4 acc)
{
	if (acc.w <= 0.0)
		return vec4(0.0);
	float scale = log10(1.0 + brightness * acc.w / max_density) / acc.w;
	return acc * scale;
}

float kernel_profile(float r, int kernel_type)
{
	if (abs(r) > 1.0)
		return 0.0;

	if (kernel_type == 0)
		return exp(-4.5 * r * r);//gaussian
	else if (kernel_type == 1)
		return 1.0 - r * r;//epanechnikov
	else if (kernel_type == 2)
		return 1.0 - abs(r);//triangle
	else
		return 1.0;//box
}

//sum of kernel_profile over the integer taps inside specified kernel and radius.
float kernel_sum(float r, int kernel_type)
{
	float m = floor(r);
	if (kernel_type == 0)//gaussian
	{
		if (r < 1.0)
			return 1.0;
		else if (r < 2.0)
			return 1.0 + 2.0 * exp(-4.5 / (r * r));
		else if (r < 3.0)
			return 1.0 + 2.0 * (exp(-4.5 / (r * r)) + exp(-18.0 / (r * r)));
		else if (r < 4.0)
			return 1.0 + 2.0 * (exp(-4.5 / (r * r)) + exp(-18.0 / (r * r)) + exp(-40.5 / (r * r)));
		else
			return 0.82869 * r + exp(-4.5 * m * m / (r * r));
	}
	else if (kernel_type == 1)//epanechnikov
		return (2.0 * m + 1.0) * (1.0 - m * (m + 1.0) / (3.0 * r * r));
	else if (kernel_type == 2)//triangle
		return (2.0 * m + 1.0) - m * (m + 1.0) / r;
	else//box
		return 2.0 * m + 1.0;
}

float calculate_weight(int offset, float r, int kernel_type)
{
	return kernel_profile(float(offset) / r, kernel_type) / kernel_sum(r, kernel_type);
}

void main()
{
	vec4 de = vec4(0.0);
	float contributed_value = 0.0;
	float contributed_value_radius = 0.0;
	int max_offset = max(1, int(ceil(de_max_radius)));
	for (int offset = -max_offset; offset <= max_offset; offset++)
	{
		int nx = int(gl_FragCoord.x);
		int ny = int(gl_FragCoord.y);
		if (de_pass == 0)
			nx += offset;//horizontal pass
		else
			ny += offset;//vertical pass

		if (nx < 0 || nx >= width || ny < 0 || ny >= height)
			continue;

		vec4 source_value;
		float radius;
		if (de_pass == 0)
		{
	        int idx = nx + ny * width;
	        vec4 bin = histogram[idx] + vec4(histogram_staging[idx]) / fixed_point_scale;
			if (bin.w <= 0.0)
				continue;
			radius = de_max_radius / pow(bin.w, de_power);
			radius = clamp(radius, de_min_radius, de_max_radius);
			//radius = max(radius, 0.25);//below this the kernel is just its center tap
			source_value = logscale(bin);
		}
		else
		{
			vec2 uv = (vec2(float(nx), float(ny)) + 0.5) / vec2(float(width), float(height));
			source_value = texture(pass_0_output_color, uv);
			radius = texture(pass_0_output_radius, uv).r;
			if (source_value.w <= 0.0 || radius <= 0.0)
				continue;
		}

		if (abs(float(offset)) > radius)
			continue;

		float weight = calculate_weight(offset, radius, de_kernel);
		de += weight * source_value;
		contributed_value += weight * source_value.w;
		contributed_value_radius += weight * source_value.w * radius;
	}

    //with separable kernel, the radius of the kernel after 1st pass is the weighted average of the radius of the contributing pixels.
	de_radius_out = contributed_value > 0.0 ? contributed_value_radius / contributed_value : 0.0;

	color = de;
}
