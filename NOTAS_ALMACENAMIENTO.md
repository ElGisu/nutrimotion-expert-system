# Regla de almacenamiento

Queda prohibido usar `localStorage` o `sessionStorage` en este proyecto.

Todo dato persistente debe guardarse en MariaDB:
- Perfil: `user_profiles`
- Sesiones: `auth_sessions`
- Platillos del dia: `generated_meals`
- Recetas completas: `generated_meals.recipe`
- Listas de compra por platillo: `generated_meals.shopping_list`
- Consumos: `meal_logs`
- Racha y logros: `meal_logs`, `generated_meals`, `user_achievements`
- Estado auxiliar de UI, chat y actividad: `user_app_state`

Si se agrega una funcion nueva, primero crear o reutilizar una tabla/API en MariaDB. No guardar datos del usuario en el navegador.
