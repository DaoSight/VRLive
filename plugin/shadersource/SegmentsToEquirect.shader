// VRLive: segmented perspective -> equirect remap.
//
// Replaces the cubemap path for the low-pass-count stereo modes. The scene is
// rendered N times (N = 3 "top/middle/bottom" or 2 "top/bottom") into plain
// perspective RTs, then this shader walks the equirect output pixel by pixel,
// rebuilds the world direction, and samples whichever segment covers it.
//
// Contrary to the cubemap path, the segment boundaries are NOT square faces:
// each segment is a general perspective frustum described by (tanH, tanV, pitch).
// That is what lets a segment be 140x90 instead of 90x90, which is the whole
// point -- fewer passes for the same covered solid angle.
//
// Azimuth matches Equirectangular.cginc exactly. Elevation does NOT, and that is
// deliberate: Lily's code writes phi = -(uv.y - 0.5) and samples faces with
// px.y = 1 - (...), but it also binds the DOWN-looking camera to the +Y face, so
// those two minuses cancel. We have no such swapped binding -- our segment
// cameras are pitched the way their names say -- so copying both minuses gives a
// perfectly self-consistent, perfectly mirrored image: "bottom/middle/top" read
// from the top down. Measured, not guessed (TestOrientation, 2026-11-22):
//   reference (cubemap):  v=1 -> (0,+1,0)   v=0 -> (0,-1,0)
//   old segment shader:   v=1 -> (0,-0.72,+0.70)  = the middle frustum's lower rim
// Hence: +phi, and v kept in the same direction as ty.
//   theta = (uv.x - 0.5) * hfov   (azimuth, uv.x = 0 is the left edge)
//   phi   = (uv.y - 0.5) * vfov   (elevation, +up, uv.y = 1 is the top row)

Shader "Hidden/VRLive/Segments"
{
	Properties
	{
		_SegTex0 ("SegTex0", 2D) = "black" {}
		_SegTex1 ("SegTex1", 2D) = "black" {}
		_SegTex2 ("SegTex2", 2D) = "black" {}

		// x = tan(horizontal fov / 2), y = tan(vertical fov / 2), z = pitch (rad)

		_SegParams0 ("SegParams0", Vector) = (2.747477, 1.0, 0.0, 0.0)
		_SegParams1 ("SegParams1", Vector) = (1.0, 0.414214, 1.178097, 0.0)
		_SegParams2 ("SegParams2", Vector) = (1.0, 0.414214, -1.178097, 0.0)

		_SegCount ("SegCount", Float) = 3
		// xyz = 每段在仰角方向上的半宽（弧度），w = 过渡带宽（弧度）。
		// 这是必要的第二个判据：只靠 frustum 边缘（edge）在「上下」方案里分不开
		// 两个段 —— 赤道正好是两段各自的下边界/上边界，edge 完全相同，
		// 于是整条赤道带都会 50/50 平均，等于把两条低分辨率边缘叠在一起。
		_SegSpan ("SegSpan", Vector) = (0.7853982, 0.3926991, 0.3926991, 0.0698132)
		_HorizontalFov ("HorizontalFov", Float) = 3.141593
		_VerticalFov ("VerticalFov", Float) = 3.141593
		_CoverFov ("CoverFov", Float) = 2.443461
		_BackgroundColor ("BackgroundColor", Color) = (0, 0, 0, 1)
		_BlendSoftness ("BlendSoftness", Float) = 8
		// 1 = 圆盘输入（每眼一面）：只读 _SegTex0，按等距鱼眼反算 UV。
		_FishMode ("FishMode", Float) = 0
		// 1 = 把 140° 方片按角度线性拉伸铺满 180°（"硬塞"）。只读 _SegTex0。
		_SegStretch ("SegStretch", Float) = 0
	}
	SubShader
	{
		Tags { "RenderType" = "Opaque" "PreviewType" = "Plane" }
		LOD 100

		Pass
		{
			CGPROGRAM
			#pragma vertex vert
			#pragma fragment frag
			#include "UnityCG.cginc"

			struct appdata
			{
				float4 vertex : POSITION;
				float2 uv : TEXCOORD0;
			};

			struct v2f
			{
				float4 vertex : SV_POSITION;
				float2 uv : TEXCOORD0;
			};

			sampler2D _SegTex0;
			sampler2D _SegTex1;
			sampler2D _SegTex2;

			float4 _SegParams0;
			float4 _SegParams1;
			float4 _SegParams2;

			float _SegCount;
			float4 _SegSpan;
			float _HorizontalFov;
			float _VerticalFov;
			float _CoverFov;
			float _BlendSoftness;
			float _FishMode;
			float _SegStretch;
			fixed4 _BackgroundColor;

			v2f vert(appdata v)
			{
				v2f o;
				o.vertex = UnityObjectToClipPos(v.vertex);
				o.uv = v.uv;
				return o;
			}

			// world -> segment camera space. The segment camera is pitched up by
			// "a" around X, so its inverse rotation is a positive X rotation.
			float3 RotX(float3 v, float a)
			{
				float c = cos(a);
				float s = sin(a);
				return float3(v.x, v.y * c - v.z * s, v.y * s + v.z * c);
			}

			// Rotation about +Y by "-a" -- i.e. the inverse of a camera yawed by
			// +a. Call it with a = the segment's yaw to bring world directions
			// back into that camera's space. (Sign check: yaw 90 degrees means
			// the camera looks down +X, so world +X must land on +Z here.)
			float3 RotY(float3 v, float a)
			{
				float c = cos(a);
				float s = sin(a);
				return float3(v.x * c - v.z * s, v.y, v.x * s + v.z * c);
			}

			fixed4 frag(v2f i) : SV_Target
			{
				float theta = (i.uv.x - 0.5) * _HorizontalFov;
				float phi = (i.uv.y - 0.5) * _VerticalFov;

				float cp = cos(phi);
				float3 dir = float3(cp * sin(theta), sin(phi), cp * cos(theta));

				// ---- 每眼一面：圆盘 -> equirect ----
				//
				// 输入是一张等距鱼眼图（GS 在光栅化前把顶点按同一个公式重投影，
				// 见 gsgen_c.h 的 FishNDC）。所以这里只要把公式倒着走一遍：
				//   极角 th = acos(dir.z)          （0 = 正前方，pi/2 = 圆周）
				//   半径   r = th / (pi/2)
				//   平面   fis = normalize(dir.xy) * r
				// 半球（z >= 0）正好映射到半径 1 的圆盘，与 equirect 的 180x180
				// 一一对应 —— 这就是它比「单个超宽透视面」划算的地方：面积按
				// 球面均匀铺开，而不是把 20 倍的像素堆在中心。
				//
				// 两边的公式必须逐字一致。GS 那边 NDC = fis（w = |p| 已经除掉），
				// 这里 uv = fis * 0.5 + 0.5，是同一个数换了个坐标。
				if (_FishMode > 0.5)
				{
					float th = acos(clamp(dir.z, -1.0, 1.0)) * 0.63661977;  // 2/pi
					float2 lat = dir.xy;
					float l2 = length(lat);
					float2 fis = (l2 > 1e-6) ? (lat / l2) * th : float2(0.0, 0.0);
					float2 suv = fis * 0.5 + 0.5;
					fixed4 fc = tex2D(_SegTex0, suv);
					// 圆盘最外圈一个像素横跨的角度远大于中心，硬切就是一圈锯齿。
					// 软 1.5% 半径，跟两面方案在分段边界上做的是同一件事。
					float rr = length(fis);
					float edge = saturate((1.0 - rr) / 0.015);
					fixed4 o = lerp(_BackgroundColor, fc, edge);
					// 圆盘内部一律不透明。fishDisc 是场景渲染的结果，它的 alpha
					// 带的是场景里半透明材质的透明度（world-space UI canvas、
					// 头发、粒子）。把它当预览面板的透明度用，结果就是画面中间
					// 「透出主窗口」—— 看着像破了洞，其实是 alpha 被带出来了。
					// 鱼眼圆盘在语义上是「一整幅画面」，没有透明度可言。
					o.a = 1.0;
					return o;
				}

				// ---- 140° 胶片硬塞进 180° ----
				//
				// 先把方向化成「针孔角度」：h = atan2(d.x, d.z) 是水平角，
				// v = atan2(d.y, d.z) 是垂直角（d 已归一化，所以 dz=0 的地方
				// atan2 仍然给出 ±90°，不会出 NaN）。再把角度乘以
				//   K = 片子的半角 / 输出的半角 = atan(tanH) / (hfov/2)
				// 之后走原来的 tan 映射：uv = tan(h*K) / tanH。
				//
				// h 走到 ±90° 时 h*K 正好 = ±70°，tan 恰好等于 tanH，uv 正好 = ±1
				// —— 整幅画面按角度**均匀**放大 90/70 = 1.286 倍，铺满 ±90°。
				// 均匀是关键：如果改成「uv 与输出像素线性对应」，中间会压扁，
				// 一个 140° 透视片自己就有 8.5 倍的边缘拉伸，再叠一层非线性
				// 会变得没法看。这里只是整体放大，透视关系保持原样。
				//
				// 代价（必须写在这）：片子中心只有约 13 px/度（4096 宽、140°，
				// tan 把像素都堆在中心），放大 1.286 倍后变成 10 px/度，而
				// 3840 宽的 180° 输出要 21.3 px/度 —— 中心是 2 倍上采样，
				// 边缘反而是 4 倍下采样。所以整幅会偏软，边缘糊、中心也糊。
				// 这是「一遍换覆盖」的账，不是 bug。
				if (_SegStretch > 0.5)
				{
					float3 d = RotX(RotY(dir, _SegParams0.w), _SegParams0.z);
					float4 so = _BackgroundColor;

					// 背后（dz < 0）没有内容，铺背景色。dz 恰好 = 0 的那一列
					// 是输出画面的左右边界，atan2 给 ±90°，映射到 uv 0/1，正常。
					if (d.z > -0.00005)
					{
						float kx = atan(_SegParams0.x) / max(0.5 * _HorizontalFov, 0.001);
						float ky = atan(_SegParams0.y) / max(0.5 * _VerticalFov, 0.001);
						// 夹住：yaw 非零时 h 会超过 ±90°，不夹的话 tan 会翻号，
						// 整块变花。夹住只是把边缘拉成一条色带，比翻号好看。
						float hmax = atan(_SegParams0.x);
						float vmax = atan(_SegParams0.y);
						float h = clamp(atan2(d.x, d.z) * kx, -hmax, hmax);
						float v = clamp(atan2(d.y, d.z) * ky, -vmax, vmax);
						float2 suv = saturate(
							float2(tan(h) / _SegParams0.x, tan(v) / _SegParams0.y) * 0.5 + 0.5);
						so = tex2D(_SegTex0, suv);
						// 与鱼眼那条同理：片子是「一整幅画面」，不要场景带出来的 alpha。
						so.a = 1.0;
					}
					return so;
				}

				float4 acc = float4(0, 0, 0, 0);
				float wsum = 0.0;

				// edge = 0 at the frustum centre, 1 exactly on its border.
				// Weight fades out over the last ~12% towards the border so that
				// two neighbouring segments cross-fade instead of showing a seam.
				// 1.02 instead of 1.0 keeps a non-zero weight right on the border,
				// otherwise both segments would hit zero there and wsum would die.
				//
				// The second factor is the elevation claim: a segment only owns the
				// elevation band around its own pitch (+-halfW). Without it the
				// top/bottom plan degenerates, since the equator sits exactly on both
				// frusta's rim and "edge" alone cannot tell them apart.
				#define ACCUM_SEG(TEX, PRM, HALFW) \
				{ \
					float4 pr = PRM; \
					float halfW = HALFW; \
					float dphi = abs(phi - pr.z); \
					float wphi = saturate((halfW + _SegSpan.w * 0.5 - dphi) / _SegSpan.w); \
					if (wphi > 0.0) \
					{ \
						float3 d = RotX(RotY(dir, pr.w), pr.z); \
						float dz = d.z; \
						if (dz > 0.0001) \
						{ \
							float tx = d.x / dz; \
							float ty = d.y / dz; \
							float edge = max(abs(tx) / pr.x, abs(ty) / pr.y); \
							float w = saturate((1.02 - edge) * _BlendSoftness) * wphi; \
							if (w > 0.0) \
							{ \
								float2 suv = float2(tx / pr.x * 0.5 + 0.5, ty / pr.y * 0.5 + 0.5); \
								acc += tex2D(TEX, suv) * w; \
								wsum += w; \
							} \
						} \
					} \
				}

				if (_SegCount > 0.5) ACCUM_SEG(_SegTex0, _SegParams0, _SegSpan.x)
				if (_SegCount > 1.5) ACCUM_SEG(_SegTex1, _SegParams1, _SegSpan.y)
				if (_SegCount > 2.5) ACCUM_SEG(_SegTex2, _SegParams2, _SegSpan.z)

				fixed4 c = _BackgroundColor;
				if (wsum > 0.00001)
					c = acc / wsum;

				// Soft cut at the covered azimuth limit: the last 1 degree fades
				// into the background colour instead of showing a hard edge.
				// Centred on the current yaw -- turning the camera moves the
				// covered window with it, so a cut centred on azimuth 0 would
				// silently crop one side of the frame after any turn.
				float halfCover = _CoverFov * 0.5;
				float fade = saturate((halfCover - abs(theta - _SegParams0.w)) / 0.0174533);
				return lerp(_BackgroundColor, c, fade);
			}
			ENDCG
		}
	}
	Fallback Off
}
